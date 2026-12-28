namespace Standards.Tests.Helpers;

/// <summary>Real git against a temporary repository: <c>a - b - c</c> on main.</summary>
public abstract class GitRepositoryTests : IDisposable
{
    private readonly TemporaryGitRepository _repository;
    private readonly GitRepository _git;
    private readonly string _a;
    private readonly string _b;
    private readonly string _c;

    protected GitRepositoryTests(string format)
    {
        _repository = new TemporaryGitRepository(format);
        _git = new GitRepository(IsolatedProcessRunner.Instance, _repository.Path);
        _a = _repository.Commit("a");
        _b = _repository.Commit("b", ("src/one file.txt", "one"), ("src/naïve.txt", "two"), ("docs/readme.md", "three"));
        _c = _repository.Commit("c", ("src/one file.txt", "changed"));
    }

    public void Dispose() => _repository.Dispose();

    [Fact]
    public void A_revision_resolves_to_its_commit()
    {
        Assert.Equal(_c, _git.ResolveCommit("HEAD"));
        Assert.Equal(_b, _git.ResolveCommit("main~1"));
        Assert.Null(_git.TryResolveCommit("no-such-branch"));
        Assert.Contains("is not a commit in", Assert.Throws<GitException>(() => _git.ResolveCommit("no-such-branch")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_blob_is_read_as_its_bytes()
    {
        // A UTF-16 file with its byte order mark, which reading it as UTF-8 text would change.
        byte[] utf16 = [0xFF, 0xFE, (byte)'h', 0, (byte)'i', 0];
        File.WriteAllBytes(Path.Combine(_repository.Path, "utf16.dic"), utf16);
        _repository.Git("add", "utf16.dic");
        _repository.Git("commit", "--quiet", "-m", "utf16");

        Assert.Equal(utf16, _git.Blob("HEAD", "utf16.dic"));
        Assert.Equal("one"u8.ToArray(), _git.Blob(_b, "src/one file.txt"));
        Assert.Null(_git.Blob(_a, "src/one file.txt"));
        Assert.Null(_git.Blob("--output=x", "src/one file.txt"));
    }

    [Fact]
    public void A_revision_that_looks_like_an_option_is_a_revision()
    {
        var file = Path.Combine(Path.GetTempPath(), $"standards-diff.{Guid.NewGuid():N}");

        Assert.Throws<GitException>(() => _git.ChangedFiles($"--output={file}"));
        Assert.False(File.Exists(file));
        Assert.Throws<GitException>(() => _git.CreateTag("--delete", _a));
    }

    [Fact]
    public void A_remote_pattern_or_path_that_looks_like_an_option_is_a_value()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"standards-injected.{Guid.NewGuid():N}");
        var clone = new GitRepository(IsolatedProcessRunner.Instance, _repository.ShallowClone(_c).Path);

        // Read as an option, this remote would run its command on the server side of the fetch.
        Assert.Throws<GitException>(() => clone.Fetch($"--upload-pack=touch {marker};false", [_a]));
        Assert.Throws<GitException>(() => clone.Fetch("origin", [$"--upload-pack=touch {marker};false"]));
        Assert.False(File.Exists(marker));

        // Read as an option, this pattern would list the tags at HEAD.
        _git.CreateTag("v1.0.0", _c);
        Assert.Empty(_git.Tags("--points-at=HEAD"));

        var worktree = _git.AddWorktree("--force", _a);
        Assert.True(Directory.Exists(Path.Combine(_repository.Path, "--force")));
        Assert.Equal(_a, worktree.ResolveCommit("HEAD"));
        _git.RemoveWorktree("--force");
        Assert.False(Directory.Exists(Path.Combine(_repository.Path, "--force")));
    }

    [Fact]
    public void A_shallow_clone_says_so_and_can_be_deepened()
    {
        var clone = _repository.ShallowClone(_c);
        var git = new GitRepository(IsolatedProcessRunner.Instance, clone.Path);

        Assert.False(_git.IsShallow());
        Assert.True(git.IsShallow());
        Assert.Null(git.TryResolveCommit(_a));

        git.Fetch("origin", [_c], depth: 3);

        Assert.Equal(_a, git.ResolveCommit(_a));
    }

    [Fact]
    public void Ancestry_is_answered_and_a_missing_commit_is_an_error()
    {
        Assert.True(_git.IsAncestor(_a, _c));
        Assert.True(_git.IsAncestor(_c, _c));
        Assert.False(_git.IsAncestor(_c, _a));

        var clone = new GitRepository(IsolatedProcessRunner.Instance, _repository.ShallowClone(_c).Path);
        var exception = Assert.Throws<GitException>(() => clone.IsAncestor(_a, _c));
        Assert.Equal(128, exception.Result.ExitCode);
        Assert.StartsWith($"git -C {clone.Path} merge-base --is-ancestor {_a} {_c} failed with exit code 128: ", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_shallow_clone_cannot_say_no()
    {
        // Both commits are here, but not the history between them.
        var clone = _repository.ShallowClone(_c);
        clone.Git("fetch", "--quiet", "--depth=1", "origin", _a);
        var git = new GitRepository(IsolatedProcessRunner.Instance, clone.Path);

        var exception = Assert.Throws<GitException>(() => git.IsAncestor(_a, _c));

        Assert.Contains("is a shallow clone", exception.Message, StringComparison.Ordinal);
        Assert.True(git.IsAncestor(_c, _c));
    }

    [Fact]
    public void The_merge_base_of_two_branches_is_where_they_part()
    {
        _repository.Git("checkout", "--quiet", "-b", "side", _b);
        var side = _repository.Commit("side");
        _repository.Git("checkout", "--quiet", "main");

        Assert.Equal(_b, _git.MergeBase("main", side));
        Assert.Equal(_b, _git.MergeBase(_c, "side"));
    }

    [Fact]
    public void Unrelated_histories_have_no_merge_base()
    {
        _repository.Git("checkout", "--quiet", "--orphan", "unrelated");
        var unrelated = _repository.Commit("unrelated");
        _repository.Git("checkout", "--quiet", "main");

        Assert.Null(_git.MergeBase(_c, unrelated));
    }

    [Fact]
    public void A_shallow_clone_cannot_say_there_is_no_merge_base()
    {
        // Both commits are here, but not the history that joins them.
        var clone = _repository.ShallowClone(_c);
        clone.Git("fetch", "--quiet", "--depth=1", "origin", _a);
        var git = new GitRepository(IsolatedProcessRunner.Instance, clone.Path);

        var exception = Assert.Throws<GitException>(() => git.MergeBase(_a, _c));

        Assert.Contains("is a shallow clone", exception.Message, StringComparison.Ordinal);
        Assert.Equal(_c, git.MergeBase(_c, _c));
    }

    [Fact]
    public void Changed_files_are_listed_as_they_are_named()
    {
        Assert.Equal(["docs/readme.md", "src/naïve.txt", "src/one file.txt"], _git.ChangedFiles($"{_a}..{_c}").Order(StringComparer.Ordinal));
        Assert.Equal(["src/one file.txt"], _git.ChangedFiles($"{_b}..{_c}"));
        Assert.Equal(["src/naïve.txt", "src/one file.txt"], _git.ChangedFiles($"{_a}...{_c}", "src").Order(StringComparer.Ordinal));
        Assert.Empty(_git.ChangedFiles($"{_c}..{_c}"));
    }

    [Fact]
    public void Tags_are_created_listed_and_read_through_to_their_commits()
    {
        _git.CreateTag("v1.0.0", _a);
        _git.CreateTag("v1.1.0", _c, message: "Release 1.1.0");
        _git.CreateTag("other", _b);

        Assert.Equal(["v1.0.0", "v1.1.0"], _git.Tags("v*"));
        Assert.Equal(["v1.0.0"], _git.Tags("v*", mergedInto: _b));
        Assert.Equal([new GitTag("v1.0.0", _a), new GitTag("v1.1.0", _c)], _git.TagCommits("v*"));
        Assert.Equal("tag", _repository.Git("cat-file", "-t", "v1.1.0"));
    }

    [Fact]
    public void A_tag_of_a_tag_is_read_through_to_its_commit_and_a_tag_of_a_tree_is_left_out()
    {
        _git.CreateTag("v1.0.0", _b, message: "Release 1.0.0");
        _repository.Git("tag", "--annotate", "--message", "Again", "v1.0.1", "v1.0.0");
        _repository.Git("tag", "v1.0.2", $"{_c}^{{tree}}");

        // v1.0.1's tag object points at v1.0.0's. Recent git peels %(*objectname) all the way, and
        // older git only once, so the helper must give the commit either way.
        Assert.Contains("type tag", _repository.Git("cat-file", "-p", "v1.0.1"), StringComparison.Ordinal);
        Assert.Equal([new GitTag("v1.0.0", _b), new GitTag("v1.0.1", _b)], _git.TagCommits("v*"));
    }

    [Fact]
    public void A_worktree_checks_out_a_commit_and_is_removed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"standards-worktree.{Guid.NewGuid():N}");
        var worktree = _git.AddWorktree(path, _a);
        try
        {
            Assert.Equal(_a, worktree.ResolveCommit("HEAD"));
            Assert.True(File.Exists(Path.Combine(path, "a.txt")));
            Assert.False(File.Exists(Path.Combine(path, "c.txt")));
        }
        finally
        {
            _git.RemoveWorktree(path);
        }

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void A_failed_call_names_the_call_and_quotes_git()
    {
        var exception = Assert.Throws<GitException>(() => _git.Run("show", "no-such-revision"));

        Assert.Equal($"git -C {_repository.Path} show no-such-revision", exception.Call);
        Assert.Contains("failed with exit code 128: fatal:", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Output_keeps_its_lines_and_loses_its_final_line_break()
    {
        Assert.Equal(Path.GetFileName(_repository.Path), Path.GetFileName(_git.TopLevel()));
        Assert.Equal(["a", "b", "c"], _git.Lines("log", "--format=%s", "--reverse"));
        Assert.Equal("changed", _git.Run("show", "HEAD:src/one file.txt"));
    }

    [Fact]
    public void Every_call_runs_in_the_repository_with_no_prompt()
    {
        var recorder = new Recorder();

        new GitRepository(recorder, "/some/repository").TryRun("status");

        var (arguments, options) = recorder.Calls.Single();
        Assert.Equal(["-C", "/some/repository", "-c", "core.quotepath=off", "-c", "log.showSignature=false", "status"], arguments);
        Assert.Equal("0", options?.Environment?["GIT_TERMINAL_PROMPT"]);
    }

    [Fact]
    public void An_environment_reaches_these_calls_and_a_worktrees()
    {
        var recorder = new Recorder();
        var git = new GitRepository(recorder, "/some/repository", new Dictionary<string, string?> { ["GH_TOKEN"] = "other", ["GIT_TERMINAL_PROMPT"] = "1" });

        git.AddWorktree("/some/worktree", "abc").TryRun("status");

        Assert.All(recorder.Calls, call =>
        {
            Assert.Equal("other", call.Options?.Environment?["GH_TOKEN"]);
            Assert.Equal("1", call.Options?.Environment?["GIT_TERMINAL_PROMPT"]);
        });
        Assert.Equal(2, recorder.Calls.Count);
    }

    private sealed class Recorder : IProcessRunner
    {
        public List<(IReadOnlyList<string> Arguments, ProcessOptions? Options)> Calls { get; } = [];

        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, ProcessOptions? options = null)
        {
            Calls.Add((arguments, options));
            return new ProcessResult(0, string.Empty, string.Empty);
        }
    }
}

public sealed class GitRepositorySha1Tests() : GitRepositoryTests(ObjectFormat.Sha1);

public sealed class GitRepositorySha256Tests() : GitRepositoryTests(ObjectFormat.Sha256);
