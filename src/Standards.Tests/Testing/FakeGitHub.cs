using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Standards.Tests.Testing;

/// <summary>
/// A <c>gh</c> that answers by route, without a network or a token. A test adds a route for each
/// call it expects, matched against the call's line: <c>METHOD path</c> for <c>gh api</c>, such as
/// <c>GET repos/o/r/pulls/1</c>, and the arguments joined by spaces for any other command, such as
/// <c>release view v1.2.3 --repo o/r</c>. Every other tool goes to <c>otherTools</c>, such as
/// <see cref="IsolatedProcessRunner.Instance"/> for real git, or is refused.
/// </summary>
/// <remarks>
/// <para>
/// A route's pattern is a regular expression that must match the whole line; its groups reach the
/// answer through <see cref="GhCall.Match"/>. The newest route that matches answers, so a test can
/// replace one a constructor added.
/// </para>
/// <para>
/// The fake runs no <c>--jq</c> filter, so a <c>gh api</c> call with one is answered only by a
/// route that declares that same filter, and answers what the filter would print; a route without
/// one answers only calls without one. A port's test cannot then pass with a filter gh would
/// answer differently. It does page: <see cref="GhAnswer.Pages"/> answers <c>--paginate --slurp</c> with every
/// page, and any other call with the first.
/// </para>
/// </remarks>
internal sealed class FakeGitHub(IProcessRunner? otherTools = null) : IProcessRunner
{
    private static readonly HashSet<string> OptionsWithValues =
    [
        "--method", "-X", "--jq", "-q", "--input", "--raw-field", "-f", "--field", "-F", "--header", "-H",
        "--template", "-t", "--hostname", "--cache", "--preview", "-p",
    ];

    private readonly List<(Regex Pattern, string? Jq, Func<GhCall, GhAnswer> Answer)> _routes = [];

    /// <summary>Every gh call, answered or not, in order.</summary>
    public List<GhCall> Calls { get; } = [];

    /// <summary>Every call no route answered, and every other tool's when there is no <c>otherTools</c>.</summary>
    public List<string> Unexpected { get; } = [];

    /// <summary>
    /// Answers the calls whose line matches the regular expression <paramref name="pattern"/>, and
    /// whose <c>--jq</c> filter, if any, is <paramref name="jq"/>, with <paramref name="answer"/>.
    /// </summary>
    public FakeGitHub On(string pattern, Func<GhCall, GhAnswer> answer, string? jq = null)
    {
        _routes.Add((new Regex($"^(?:{pattern})\\z", RegexOptions.CultureInvariant), jq, answer));
        return this;
    }

    /// <inheritdoc cref="On(string, Func{GhCall, GhAnswer}, string?)"/>
    public FakeGitHub On(string pattern, GhAnswer answer, string? jq = null) => On(pattern, _ => answer, jq);

    /// <summary>
    /// Answers the <c>gh api</c> calls to exactly <paramref name="path"/>, query included and
    /// nothing escaped, with <paramref name="method"/> and the filter <paramref name="jq"/>, if any.
    /// </summary>
    public FakeGitHub OnPath(string method, string path, Func<GhCall, GhAnswer> answer, string? jq = null) =>
        On($"{Regex.Escape(method)} {Regex.Escape(path)}", answer, jq);

    /// <inheritdoc cref="OnPath(string, string, Func{GhCall, GhAnswer}, string?)"/>
    public FakeGitHub OnPath(string method, string path, GhAnswer answer, string? jq = null) => OnPath(method, path, _ => answer, jq);

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, ProcessOptions? options = null)
    {
        if (fileName != "gh")
        {
            if (otherTools is not null)
            {
                return otherTools.Run(fileName, arguments, options);
            }

            Unexpected.Add($"{fileName} {string.Join(' ', arguments)}");
            return new ProcessResult(127, string.Empty, $"{fileName}: not expected by this test");
        }

        var call = Parse(arguments, options);
        Calls.Add(call);
        string? otherFilter = null;
        for (var index = _routes.Count - 1; index >= 0; index--)
        {
            var (pattern, jq, answer) = _routes[index];
            if (pattern.Match(call.Line) is not { Success: true } match)
            {
                continue;
            }

            // A command's filter is in its line already; an API call's must be the route's.
            if (call.Method is not null && !string.Equals(jq, call.Jq, StringComparison.Ordinal))
            {
                otherFilter ??= jq ?? "none";
                continue;
            }

            return answer(call with { Match = match }).ToResult(call, options?.StandardOutputFile);
        }

        var problem = otherFilter is null
            ? $"no route for gh {call.Line}"
            : $"gh {call.Line} has the filter {call.Jq ?? "none"}, but its route declares {otherFilter}";
        Unexpected.Add(problem);
        return new ProcessResult(1, string.Empty, problem);
    }

    private static GhCall Parse(IReadOnlyList<string> arguments, ProcessOptions? options)
    {
        var token = options?.Environment?.GetValueOrDefault("GH_TOKEN");
        if (arguments.Count == 0 || arguments[0] != "api")
        {
            return new GhCall(string.Join(' ', arguments), null, null, arguments, token, options?.StandardInput);
        }

        string? method = null;
        string? path = null;
        var hasBody = false;
        for (var index = 1; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (OptionsWithValues.Contains(argument) && index + 1 < arguments.Count)
            {
                var value = arguments[++index];
                switch (argument)
                {
                    case "--method" or "-X":
                        method = value.ToUpperInvariant();
                        break;
                    case "--input" or "--raw-field" or "-f" or "--field" or "-F":
                        hasBody = true;
                        break;
                }
            }
            else if (!argument.StartsWith('-') && path is null)
            {
                path = argument.TrimStart('/');
            }
        }

        // As gh does: a call with a body is a POST unless it says otherwise.
        method ??= hasBody ? "POST" : "GET";
        return new GhCall($"{method} {path}", method, path, arguments, token, options?.StandardInput);
    }
}

/// <summary>A call the fake <c>gh</c> received.</summary>
/// <param name="Line">What routes match: <c>METHOD path</c> for <c>gh api</c>, or the arguments.</param>
/// <param name="Method">The HTTP method of a <c>gh api</c> call; null for another command.</param>
/// <param name="Path">The path, query included, of a <c>gh api</c> call; null for another command.</param>
/// <param name="Arguments">Every argument gh was given.</param>
/// <param name="Token">The <c>GH_TOKEN</c> given to this call alone, or null for the job's.</param>
/// <param name="Input">What was written to gh's standard input, such as a <c>--input -</c> body.</param>
internal sealed record GhCall(
    string Line,
    string? Method,
    string? Path,
    IReadOnlyList<string> Arguments,
    string? Token,
    string? Input)
{
    /// <summary>The route's match, for its groups.</summary>
    public Match Match { get; init; } = Match.Empty;

    public bool Paginated => Arguments.Contains("--paginate");

    public bool Slurped => Arguments.Contains("--slurp");

    /// <summary>The <c>--jq</c> filter, which the fake does not run.</summary>
    public string? Jq => Option("--jq");

    /// <summary>The value given for <paramref name="name"/>, such as <c>--method</c>, or null.</summary>
    public string? Option(string name)
    {
        for (var index = 0; index + 1 < Arguments.Count; index++)
        {
            if (Arguments[index] == name)
            {
                return Arguments[index + 1];
            }
        }

        return null;
    }

    /// <summary>A group of the route's match, by number.</summary>
    public string this[int group] => Match.Groups[group].Value;

    /// <summary>A group of the route's match, by name.</summary>
    public string this[string group] => Match.Groups[group].Value;

    /// <summary>The body, read as JSON.</summary>
    public JsonElement Body()
    {
        Assert.False(Input is null, $"gh {Line} was sent no body.");
        using var document = JsonDocument.Parse(Input!);
        return document.RootElement.Clone();
    }
}

/// <summary>What the fake <c>gh</c> answers.</summary>
internal sealed record GhAnswer(int ExitCode, IReadOnlyList<string> Documents, string StandardError)
{
    /// <summary>One JSON document, as most of the API answers.</summary>
    public static GhAnswer Json(string json) => new(0, [json], string.Empty);

    /// <summary>Pages of a listing, each a JSON document, as <c>--paginate</c> reads them.</summary>
    public static GhAnswer Pages(params string[] pages) => new(0, pages, string.Empty);

    /// <summary>Text, as a command other than <c>gh api</c> prints.</summary>
    public static GhAnswer Text(string text) => new(0, [text], string.Empty);

    /// <summary>Success, and nothing printed, as a <c>204 No Content</c> is.</summary>
    public static GhAnswer Nothing { get; } = new(0, [string.Empty], string.Empty);

    /// <summary>An HTTP error, as gh reports one: the body on standard output, the status on standard error.</summary>
    public static GhAnswer Status(int status, string message) =>
        new(
            1,
            [string.Create(CultureInfo.InvariantCulture, $$"""{"message":"{{JsonEncodedText.Encode(message)}}","status":"{{status}}"}""")],
            string.Create(CultureInfo.InvariantCulture, $"gh: {message} (HTTP {status})"));

    public static GhAnswer NotFound { get; } = Status(404, "Not Found");

    /// <summary>A failure with no HTTP status, such as a network error.</summary>
    public static GhAnswer Failure(string message) => new(1, [string.Empty], message);

    /// <summary>Bytes, such as a package, as a download writes them to its file.</summary>
    public static GhAnswer Bytes(byte[] content) => new(0, [string.Empty], string.Empty) { Content = content };

    /// <summary>What a call that writes its output to a file gets, byte for byte; null writes the document as UTF-8.</summary>
    public byte[]? Content { get; init; }

    internal ProcessResult ToResult(GhCall call, string? outputFile = null)
    {
        var output = call.Paginated && call.Slurped
            ? $"[{string.Join(',', Documents)}]"
            : call.Paginated ? string.Concat(Documents) : Documents.Count > 0 ? Documents[0] : string.Empty;
        if (outputFile is not null)
        {
            // As the runner does: the output goes to the file, and none is returned.
            File.WriteAllBytes(outputFile, Content ?? System.Text.Encoding.UTF8.GetBytes(output));
            return new ProcessResult(ExitCode, string.Empty, StandardError);
        }

        return new ProcessResult(ExitCode, output.Length > 0 && !output.EndsWith('\n') ? output + "\n" : output, StandardError);
    }
}
