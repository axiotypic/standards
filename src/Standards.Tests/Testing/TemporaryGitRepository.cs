namespace Standards.Tests.Testing;

/// <summary>
/// A git repository in a temporary folder, deleted with it, for real git to run against. Its
/// branch is <c>main</c>, it commits as <c>ci</c> without signing or hooks, and a clone may fetch
/// any of its commits by ID, as a CI checkout does.
/// </summary>
public sealed class TemporaryGitRepository : IDisposable
{
    private static readonly IsolatedProcessRunner Processes = IsolatedProcessRunner.Instance;
    private readonly string? _scratch;
    private readonly string _format;

    /// <summary>A new, empty repository, whose IDs are in <paramref name="format"/>.</summary>
    public TemporaryGitRepository(string format = ObjectFormat.Sha1)
    {
        _format = format;
        _scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"standards-tests.{Guid.NewGuid():N}");
        Path = System.IO.Path.Combine(_scratch, "repository");
        Directory.CreateDirectory(Path);
        Git("init", "--quiet", "--initial-branch=main", $"--object-format={format}");
        Configure();
        // A CI checkout fetches a commit by its ID.
        Git("config", "uploadpack.allowAnySHA1InWant", "true");
    }

    // A clone, in its origin's folder and deleted with it.
    private TemporaryGitRepository(string path, string format)
    {
        _format = format;
        Path = path;
        Directory.CreateDirectory(Path);
        Git("init", "--quiet", "--initial-branch=main", $"--object-format={format}");
        Configure();
    }

    /// <summary>The repository's folder.</summary>
    public string Path { get; }

    /// <summary>The repository as a remote, for a clone or a fetch.</summary>
    public string Url => new Uri(Path).AbsoluteUri;

    /// <summary>
    /// Commits <paramref name="files"/>, as paths and their text, or, when there are none, a file
    /// named after <paramref name="message"/>. Returns the new commit's ID.
    /// </summary>
    public string Commit(string message, params (string Path, string Text)[] files)
    {
        if (files.Length == 0)
        {
            files = [($"{message}.txt", message)];
        }

        foreach (var (file, text) in files)
        {
            var full = System.IO.Path.Combine(Path, file);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        Git("add", "--all");
        Git("commit", "--quiet", "--no-verify", "-m", message);
        return Git("rev-parse", "HEAD");
    }

    /// <summary>
    /// A new repository holding <paramref name="commit"/> with <paramref name="depth"/> commits of
    /// history, checked out and detached, and this one as its <c>origin</c>, as a CI checkout has.
    /// </summary>
    public TemporaryGitRepository ShallowClone(string commit, int depth = 1)
    {
        var root = _scratch ?? throw new InvalidOperationException("Clone the origin, not a clone.");
        var clone = new TemporaryGitRepository(System.IO.Path.Combine(root, $"clone.{Guid.NewGuid():N}"[..14]), _format);
        clone.Git("remote", "add", "origin", Url);
        clone.Git("fetch", "--quiet", "--no-tags", $"--depth={depth}", "origin", commit);
        clone.Git("checkout", "--quiet", "--detach", commit);
        return clone;
    }

    /// <summary>Runs git here and returns what it printed, trimmed, failing the test if git fails.</summary>
    public string Git(params string[] arguments)
    {
        var result = TryGit(arguments);
        Assert.True(result.Succeeded, $"git {string.Join(' ', arguments)} failed: {result.Text}");
        return result.StandardOutput.Trim();
    }

    /// <summary>Runs git here and returns what it left, failed or not.</summary>
    internal ProcessResult TryGit(params string[] arguments) => Processes.Run("git", ["-C", Path, .. arguments]);

    public void Dispose()
    {
        // A clone is deleted with its origin.
        if (_scratch is null)
        {
            return;
        }

        try
        {
            // Git marks its object files read-only, which stops a delete on Windows.
            foreach (var file in Directory.EnumerateFiles(_scratch, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_scratch, recursive: true);
        }
        catch (IOException)
        {
            // A scratch folder left in the temporary directory fails no test.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Configure()
    {
        Git("config", "user.name", "ci");
        Git("config", "user.email", "ci@example.invalid");
        Git("config", "commit.gpgsign", "false");
        Git("config", "tag.gpgsign", "false");
    }
}
