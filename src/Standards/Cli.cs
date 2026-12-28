using System.CommandLine;
using Standards.OwnRelease;
using Standards.Tiers;

namespace Standards;

/// <summary>
/// The command line. Everything a command touches outside the process comes in through
/// <see cref="Run"/>, so a test runs the whole command line, parsing included, in memory.
/// </summary>
internal static class Cli
{
    public static int Run(
        IReadOnlyList<string> arguments,
        IProcessRunner processes,
        Func<string, string?> environment,
        TextWriter output,
        TextWriter error)
    {
        var actions = new GitHubActions(environment, output);
        // Read when a command needs it, once: a command that acts on no organisation's value, such as
        // check, runs without the file.
        ParseResult? parsed = null;
        var path = new Option<string>("--settings")
        {
            Description = $"The settings file, for a repository that runs this tool with its own. Defaults to the file {StandardsSettings.PathVariable} names.",
            Recursive = true,
        };
        path.Validators.Add(result =>
        {
            if (string.IsNullOrWhiteSpace(result.GetValueOrDefault<string>()))
            {
                result.AddError("--settings names no file.");
            }
        });
        var settings = new Lazy<StandardsSettings>(() => StandardsSettings.Read(parsed?.GetValue(path) ?? environment(StandardsSettings.PathVariable)));
        var root = new RootCommand("Copies tiers of standards into repositories, checks the copies, and releases the repository that holds them.")
        {
            ReleaseCommand.Create(processes, actions, settings, output),
            path,
        };
        foreach (var command in TierCommands.Create(processes, actions, settings, output))
        {
            root.Add(command);
        }

        return Invoke(root, arguments, actions, output, error, result => parsed = result);
    }

    /// <summary>
    /// Parses and runs <paramref name="arguments"/>. A failure no command handles fails the step
    /// with one error annotation that says why: a gh or git failure's message names the call and
    /// quotes the tool, and a <see cref="CommandException"/> says which rule an input broke.
    /// Anything else is a fault, whose stack also goes to the error stream for whoever fixes it.
    /// </summary>
    internal static int Invoke(RootCommand root, IReadOnlyList<string> arguments, GitHubActions actions, TextWriter output, TextWriter error, Action<ParseResult>? parsed = null)
    {
        // An action's inputs are values, never files of more arguments: without this, a branch
        // named @feature would be read as a response file.
        var parser = new ParserConfiguration { ResponseFileTokenReplacer = null };
        var invocation = new InvocationConfiguration { Output = output, Error = error, EnableDefaultExceptionHandler = false };
        try
        {
            var result = root.Parse(arguments, parser);
            parsed?.Invoke(result);
            return result.Invoke(invocation);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            actions.Error(exception.Message, title: arguments.Count > 0 ? $"standards {arguments[0]} failed" : "standards failed");
            if (exception is not (ToolException or CommandException))
            {
                error.WriteLine(exception);
            }

            return 1;
        }
    }
}
