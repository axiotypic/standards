namespace Standards.Tests.Testing;

/// <summary>
/// A <see cref="SystemProcessRunner"/> whose git reads no configuration but a repository's own:
/// not the developer's global or system files, where a <c>tag.sort</c>, a hook path or signing
/// would change what a test sees, and not a <c>GIT_DIR</c> or <c>GIT_INDEX_FILE</c> the test
/// process inherited, as it does when run from a git hook. Use it wherever a test runs real git.
/// </summary>
internal sealed class IsolatedProcessRunner : IProcessRunner
{
    private static readonly Lazy<string> EmptyConfiguration = new(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"standards-tests.{Guid.NewGuid():N}.gitconfig");
        File.WriteAllText(path, string.Empty);
        return path;
    });

    private readonly SystemProcessRunner _system = new();

    public static IsolatedProcessRunner Instance { get; } = new();

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, ProcessOptions? options = null)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = EmptyConfiguration.Value,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_DIR"] = null,
            ["GIT_INDEX_FILE"] = null,
            ["GIT_WORK_TREE"] = null,
        };
        foreach (var (name, value) in options?.Environment ?? new Dictionary<string, string?>())
        {
            environment[name] = value;
        }

        return _system.Run(fileName, arguments, (options ?? new ProcessOptions()) with { Environment = environment });
    }
}
