namespace Standards.Tests.OwnRelease;

/// <summary>
/// A clone with a bare origin, both in a temporary folder, as the release workflow's checkout with
/// every tag and origin/main. Its first commit, tagged <c>v0.1.0</c> or the tag given, is on main.
/// git reads no configuration but the clone's own.
/// </summary>
internal sealed class ReleaseRepository : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("standards-release.");

    public ReleaseRepository(string format, string firstRelease = "v0.1.0", params (string Path, string Text)[] firstFiles)
    {
        Origin = System.IO.Path.Combine(_folder.FullName, "origin.git");
        Path = System.IO.Path.Combine(_folder.FullName, "clone");
        Directory.CreateDirectory(Origin);
        Directory.CreateDirectory(Path);
        GitIn(Origin, "init", "--quiet", "--bare", "--initial-branch=main", $"--object-format={format}");
        Git("init", "--quiet", "--initial-branch=main", $"--object-format={format}");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        Git("config", "commit.gpgsign", "false");
        Git("config", "tag.gpgsign", "false");
        Git("remote", "add", "origin", Origin);
        foreach (var (path, text) in firstFiles)
        {
            Write(path, text);
        }

        Git("add", "--all");
        Git("commit", "--quiet", "--allow-empty", "-m", "first");
        Git("tag", firstRelease);
        Git("push", "--quiet", "origin", "main", firstRelease);
        Git("fetch", "--quiet", "origin");
    }

    public string Origin { get; }

    public string Path { get; }

    public string Folder => _folder.FullName;

    public string Head => Git("rev-parse", "HEAD");

    public string Git(params string[] arguments) => GitIn(Path, arguments);

    public static string GitIn(string directory, params string[] arguments)
    {
        var result = IsolatedProcessRunner.Instance.Run("git", ["-C", directory, .. arguments]);
        Assert.True(result.Succeeded, $"git {string.Join(' ', arguments)} failed: {result.Text}");
        return result.StandardOutput.Trim();
    }

    public void Write(string path, string text)
    {
        var full = System.IO.Path.Combine(Path, path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    /// <summary>Commits every change, or nothing, to main, pushes it and fetches, as a merge to main does. Returns the commit.</summary>
    public string Merge(string subject, string body = "")
    {
        Git("add", "--all");
        if (body.Length > 0)
        {
            Git("commit", "--quiet", "--allow-empty", "-m", subject, "-m", body);
        }
        else
        {
            Git("commit", "--quiet", "--allow-empty", "-m", subject);
        }

        Git("push", "--quiet", "origin", "HEAD:main");
        Git("fetch", "--quiet", "origin");
        return Head;
    }

    /// <summary>A release as <c>release create</c> makes it: a commit on top of main's head, tagged, off main, and pushed.</summary>
    public void Release(string tag)
    {
        var source = Head;
        Git("checkout", "--quiet", "--detach", source);
        Git("commit", "--quiet", "--allow-empty", "-m", $"chore(release): {tag}", "-m", $"Release-Source: {source}");
        Git("tag", tag);
        Git("checkout", "--quiet", "main");
        Git("push", "--quiet", "origin", tag);
    }

    public void Dispose()
    {
        try
        {
            // Git marks its object files read-only, which stops a delete on Windows.
            foreach (var file in Directory.EnumerateFiles(_folder.FullName, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            _folder.Delete(recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
