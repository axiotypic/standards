namespace Standards.Tests.Testing;

/// <summary>
/// A GitHub Actions job for a command to run in: its environment variables, with
/// <c>GITHUB_OUTPUT</c>, <c>GITHUB_ENV</c> and <c>GITHUB_STEP_SUMMARY</c> naming files in a
/// temporary folder, and its log. <see cref="Run"/> runs the whole command line, as an action does;
/// <see cref="Outputs"/>, <see cref="ExportedVariables"/> and <see cref="Summary"/> read back what
/// it wrote, as the runner would. Its settings are those of a made-up organisation, acme-org, so a
/// test that passes shows the value came from them.
/// </summary>
internal sealed class FakeJob : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"standards-job.{Guid.NewGuid():N}");

    public FakeJob()
    {
        Directory.CreateDirectory(_directory);
        OutputFile = Path.Combine(_directory, "output");
        EnvironmentFile = Path.Combine(_directory, "env");
        SummaryFile = Path.Combine(_directory, "summary");
        Variables["GITHUB_OUTPUT"] = OutputFile;
        Variables["GITHUB_ENV"] = EnvironmentFile;
        Variables["GITHUB_STEP_SUMMARY"] = SummaryFile;
        Variables[StandardsSettings.PathVariable] = RepositoryFiles.Settings;
        Actions = new GitHubActions(Variable, Log);
    }

    /// <summary>The job's environment variables. Add <c>GITHUB_SHA</c> and the like as a test needs them.</summary>
    public Dictionary<string, string> Variables { get; } = [];

    /// <summary>The step's log: its standard output, workflow commands included.</summary>
    public StringWriter Log { get; } = new();

    /// <summary>The step's standard error.</summary>
    public StringWriter Errors { get; } = new();

    /// <summary>The job, as a command sees it, writing to <see cref="Log"/>.</summary>
    public GitHubActions Actions { get; }

    public string OutputFile { get; }

    public string EnvironmentFile { get; }

    public string SummaryFile { get; }

    /// <summary>The step outputs written, by name.</summary>
    public IReadOnlyDictionary<string, string> Outputs => ReadCommandFile(OutputFile);

    /// <summary>The variables set for later steps, by name.</summary>
    public IReadOnlyDictionary<string, string> ExportedVariables => ReadCommandFile(EnvironmentFile);

    /// <summary>The step summary written, or an empty string.</summary>
    public string Summary => File.Exists(SummaryFile) ? File.ReadAllText(SummaryFile) : string.Empty;

    /// <summary>A variable's value, or null when it is not set: what <see cref="Cli.Run"/> reads.</summary>
    public string? Variable(string name) => Variables.GetValueOrDefault(name);

    /// <summary>Runs <c>standards</c> with <paramref name="arguments"/>, and returns its exit code.</summary>
    public int Run(IProcessRunner processes, params string[] arguments) =>
        Cli.Run(arguments, processes, Variable, Log, Errors);

    /// <summary>Removes the job's files, as a run outside a job has none.</summary>
    public void LeaveJob()
    {
        Variables.Remove("GITHUB_OUTPUT");
        Variables.Remove("GITHUB_ENV");
        Variables.Remove("GITHUB_STEP_SUMMARY");
    }

    /// <summary>
    /// Reads a <c>GITHUB_OUTPUT</c> or <c>GITHUB_ENV</c> file as the runner does: <c>name=value</c>
    /// lines, and <c>name&lt;&lt;delimiter</c> blocks for values with line breaks. A later value
    /// replaces an earlier one. A file that does not exist is empty.
    /// </summary>
    public static Dictionary<string, string> ReadCommandFile(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return values;
        }

        var lines = File.ReadAllText(path).Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0)
            {
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            var heredoc = line.IndexOf("<<", StringComparison.Ordinal);
            if (heredoc > 0 && (equals < 0 || heredoc < equals))
            {
                var delimiter = line[(heredoc + 2)..];
                var end = Array.IndexOf(lines, delimiter, index + 1);
                Assert.True(end > index, $"{path} opens {line} and never closes it.");
                values[line[..heredoc]] = string.Join('\n', lines[(index + 1)..end]);
                index = end;
            }
            else
            {
                Assert.True(equals > 0, $"{path} has a line that is not name=value: {line}");
                values[line[..equals]] = line[(equals + 1)..];
            }
        }

        return values;
    }

    public void Dispose()
    {
        Log.Dispose();
        Errors.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A folder left in the temporary directory fails no test.
        }
    }
}
