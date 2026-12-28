using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Standards;

/// <summary>
/// The parts of a GitHub Actions job a command reads and writes: its environment variables, its
/// step outputs, the environment of later steps, the step summary, and the workflow commands in its
/// log: masks, annotations and groups. Names and values are checked before anything is written, so
/// a value cannot end early and set something else.
/// </summary>
/// <remarks>
/// Outside a job there is no <c>GITHUB_OUTPUT</c>, <c>GITHUB_ENV</c> or
/// <c>GITHUB_STEP_SUMMARY</c>. Outputs and the summary then go to the log, and an environment
/// variable's name alone does, since its value may be a secret.
/// </remarks>
internal sealed partial class GitHubActions(Func<string, string?> environment, TextWriter log)
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The variable's value, or an empty string when it is not set.</summary>
    public string Variable(string name) => environment(name) ?? string.Empty;

    /// <summary>Writes one step output. A value with line breaks is written in the delimited form.</summary>
    public void SetOutput(string name, string value) => SetOutputs((name, value));

    /// <summary>
    /// Writes step outputs, all or none: every name and value is checked before any is written.
    /// A name is letters, digits, <c>-</c> and <c>_</c>, as <c>release-url</c> is.
    /// </summary>
    public void SetOutputs(params (string Name, string Value)[] outputs)
    {
        var text = new StringBuilder();
        foreach (var (name, value) in outputs)
        {
            if (!OutputName().IsMatch(name))
            {
                throw new ArgumentException($"'{name}' is not an output name: use letters, digits, '-' and '_', starting with a letter or '_'.", nameof(outputs));
            }

            Append(text, "Output", name, value);
        }

        var file = Variable("GITHUB_OUTPUT");
        if (file.Length > 0)
        {
            File.AppendAllText(file, text.ToString(), Utf8);
        }
        else
        {
            log.Write(text.ToString());
        }
    }

    /// <summary>
    /// Sets <paramref name="name"/> in the environment of the job's later steps. A name is letters,
    /// digits and <c>_</c>, and never one the runner owns, such as <c>GITHUB_*</c>, nor
    /// <c>NODE_OPTIONS</c>, which the runner refuses. Mask a secret
    /// value with <see cref="Mask"/> first.
    /// </summary>
    public void SetEnvironment(string name, string value)
    {
        if (!EnvironmentName().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not an environment variable name: use letters, digits and '_', starting with a letter or '_'.", nameof(name));
        }

        if (RunnerName().IsMatch(name))
        {
            throw new ArgumentException($"{name} belongs to the runner, so a step cannot set it.", nameof(name));
        }

        if (string.Equals(name, "NODE_OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            // The runner refuses it too: it would change every later JavaScript action.
            throw new ArgumentException("NODE_OPTIONS cannot be set for later steps.", nameof(name));
        }

        var text = new StringBuilder();
        Append(text, "Environment variable", name, value);

        var file = Variable("GITHUB_ENV");
        if (file.Length > 0)
        {
            File.AppendAllText(file, text.ToString(), Utf8);
        }
        else
        {
            log.WriteLine($"{name} would be set for later steps; there is no GITHUB_ENV.");
        }
    }

    /// <summary>Appends Markdown to the step summary, ending it with a line break.</summary>
    public void AppendSummary(string markdown)
    {
        var text = markdown.EndsWith('\n') ? markdown : markdown + "\n";
        var file = Variable("GITHUB_STEP_SUMMARY");
        if (file.Length > 0)
        {
            File.AppendAllText(file, text, Utf8);
        }
        else
        {
            log.Write(text);
        }
    }

    /// <summary>
    /// Hides <paramref name="secret"/> in the rest of the job's log. Each line of a value with line
    /// breaks is masked on its own, since the runner masks a line at a time.
    /// </summary>
    public void Mask(string secret)
    {
        foreach (var line in secret.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            log.WriteLine($"::add-mask::{EscapeData(line)}");
        }
    }

    /// <summary>An error annotation, optionally titled and placed at a file and line.</summary>
    public void Error(string message, string? title = null, string? file = null, int? line = null) =>
        Annotate("error", message, title, file, line);

    /// <summary>A warning annotation, optionally titled and placed at a file and line.</summary>
    public void Warning(string message, string? title = null, string? file = null, int? line = null) =>
        Annotate("warning", message, title, file, line);

    /// <summary>A notice annotation, optionally titled and placed at a file and line.</summary>
    public void Notice(string message, string? title = null, string? file = null, int? line = null) =>
        Annotate("notice", message, title, file, line);

    /// <summary>
    /// Stops the runner reading workflow commands until the result is disposed, so text from
    /// elsewhere, such as another job's log, can be written as it is: a line in it that begins
    /// <c>::</c> cannot then set a mask, an annotation or anything else.
    /// </summary>
    public IDisposable StopCommands()
    {
        // A token the text cannot know, so it cannot resume commands itself.
        var token = Guid.NewGuid().ToString("N");
        log.WriteLine($"::stop-commands::{token}");
        return new Resume(log, $"::{token}::");
    }

    /// <summary>Folds the log lines written until the result is disposed under <paramref name="title"/>.</summary>
    public IDisposable Group(string title)
    {
        log.WriteLine($"::group::{EscapeData(title)}");
        return new Resume(log, "::endgroup::");
    }

    private void Annotate(string level, string message, string? title, string? file, int? line)
    {
        var properties = new List<string>();
        if (!string.IsNullOrEmpty(title))
        {
            properties.Add($"title={EscapeProperty(title)}");
        }

        if (!string.IsNullOrEmpty(file))
        {
            properties.Add($"file={EscapeProperty(file)}");
        }

        if (line is { } number)
        {
            properties.Add(string.Create(CultureInfo.InvariantCulture, $"line={number}"));
        }

        var separator = properties.Count > 0 ? " " : string.Empty;
        log.WriteLine($"::{level}{separator}{string.Join(',', properties)}::{EscapeData(message)}");
    }

    /// <summary>
    /// <c>name=value</c>, or, for a value with a line break, <c>name&lt;&lt;delimiter</c>, the value
    /// and the delimiter on lines of their own.
    /// </summary>
    private static void Append(StringBuilder text, string kind, string name, string value)
    {
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException($"{kind} {name} contains a NUL character.", nameof(value));
        }

        if (!value.AsSpan().ContainsAny('\r', '\n'))
        {
            text.Append(name).Append('=').Append(value).Append('\n');
            return;
        }

        // A delimiter the value does not hold, so the value cannot end itself early.
        var delimiter = $"ghadelimiter_{Guid.NewGuid():N}";
        if (value.Contains(delimiter, StringComparison.Ordinal))
        {
            throw new ArgumentException($"{kind} {name} contains its own delimiter.", nameof(value));
        }

        text.Append(name).Append("<<").Append(delimiter).Append('\n')
            .Append(value).Append('\n')
            .Append(delimiter).Append('\n');
    }

    // As the runner's toolkit escapes a workflow command's message and its properties.
    private static string EscapeData(string value) =>
        value.Replace("%", "%25", StringComparison.Ordinal)
            .Replace("\r", "%0D", StringComparison.Ordinal)
            .Replace("\n", "%0A", StringComparison.Ordinal);

    private static string EscapeProperty(string value) =>
        EscapeData(value)
            .Replace(":", "%3A", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_-]*\z")]
    private static partial Regex OutputName();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex EnvironmentName();

    [GeneratedRegex(@"^(GITHUB|RUNNER|ACTIONS)_", RegexOptions.IgnoreCase)]
    private static partial Regex RunnerName();

    /// <summary>Writes <paramref name="line"/> once, when first disposed.</summary>
    private sealed class Resume(TextWriter log, string line) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (!_done)
            {
                _done = true;
                log.WriteLine(line);
            }
        }
    }
}
