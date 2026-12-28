namespace Standards;

/// <summary>A tag and the commit it points at, through any annotated tag object.</summary>
internal sealed record GitTag(string Name, string Commit);

/// <summary>
/// <c>git</c> in one repository, for the calls the actions make most. Each call runs as
/// <c>git -C &lt;path&gt;</c> with paths printed as they are (<c>core.quotepath=off</c>), commit
/// signatures left out of logs, and no prompt for a credential. A failed call is a
/// <see cref="GitException"/> that names it; <see cref="TryRun"/> leaves a failure to the caller.
/// A value from an input, such as a revision, remote, pattern or path, follows
/// <c>--end-of-options</c>, so it is never read as an option.
/// </summary>
internal sealed class GitRepository
{
    private readonly IProcessRunner _processes;
    private readonly IReadOnlyDictionary<string, string?>? _environment;
    private readonly ProcessOptions _options;

    /// <param name="processes">Runs <c>git</c>.</param>
    /// <param name="path">The repository's directory.</param>
    /// <param name="environment">
    /// Variables for these calls alone, such as <c>GH_TOKEN</c> for a fetch whose credential helper
    /// is <c>!gh auth git-credential</c>. A null value removes one.
    /// </param>
    public GitRepository(IProcessRunner processes, string path, IReadOnlyDictionary<string, string?>? environment = null)
    {
        _processes = processes;
        _environment = environment;
        Path = path;
        // A job has nobody to answer a prompt: without this, a fetch that needs a credential would wait.
        var variables = new Dictionary<string, string?>(StringComparer.Ordinal) { ["GIT_TERMINAL_PROMPT"] = "0" };
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            variables[name] = value;
        }

        _options = new ProcessOptions { Environment = variables };
    }

    /// <summary>The repository's directory, as given.</summary>
    public string Path { get; }

    /// <summary>Runs git and returns its standard output, without its trailing line breaks.</summary>
    public string Run(params string[] arguments)
    {
        var result = TryRun(arguments);
        return result.Succeeded
            ? result.StandardOutput.TrimEnd('\r', '\n')
            : throw new GitException(Call(arguments), result);
    }

    /// <summary>Runs git and returns what it left, failed or not, such as for an exit code that is an answer.</summary>
    public ProcessResult TryRun(params string[] arguments) =>
        _processes.Run("git", ["-C", Path, "-c", "core.quotepath=off", "-c", "log.showSignature=false", .. arguments], _options);

    /// <summary>Runs git and returns the lines it printed, leaving out empty ones.</summary>
    public IReadOnlyList<string> Lines(params string[] arguments) =>
        Run(arguments).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // --- rev-parse --------------------------------------------------------------------------------

    /// <summary>The full SHA of the commit <paramref name="revision"/> names; throws when it names none.</summary>
    public string ResolveCommit(string revision) =>
        TryResolveCommit(revision) ?? throw new GitException(
            $"{revision} is not a commit in {Path}. A checkout may need more history: fetch it, or check out with fetch-depth: 0.",
            Call(["rev-parse", "--verify", revision]),
            new ProcessResult(1, string.Empty, string.Empty));

    /// <summary>The full SHA of the commit <paramref name="revision"/> names, or null when it names none here.</summary>
    public string? TryResolveCommit(string revision)
    {
        var result = TryRun("rev-parse", "--verify", "--quiet", "--end-of-options", $"{revision}^{{commit}}");
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    /// <summary>Whether the repository is a shallow clone, as a CI checkout with <c>fetch-depth: 1</c> is.</summary>
    public bool IsShallow() => Run("rev-parse", "--is-shallow-repository") == "true";

    /// <summary>The top of the working tree that holds <see cref="Path"/>.</summary>
    public string TopLevel() => Run("rev-parse", "--show-toplevel");

    /// <summary>
    /// The bytes of <paramref name="path"/> at <paramref name="revision"/>, as committed, or null when
    /// the revision has no such file. Bytes, not text: a file may be UTF-16, or start with a byte order
    /// mark that reading it as UTF-8 would drop.
    /// </summary>
    public byte[]? Blob(string revision, string path)
    {
        var name = $"{revision}:{path}";
        if (!TryRun("cat-file", "-e", "--end-of-options", name).Succeeded)
        {
            return null;
        }

        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"standards-blob.{Guid.NewGuid():N}");
        try
        {
            var result = _processes.Run("git", ["-C", Path, "cat-file", "blob", "--end-of-options", name], _options with { StandardOutputFile = file });
            return result.Succeeded ? File.ReadAllBytes(file) : throw new GitException(Call(["cat-file", "blob", name]), result);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // --- merge-base -------------------------------------------------------------------------------

    /// <summary>
    /// The best common ancestor of two commits, or null when they share none. Throws when git
    /// finds none in a shallow clone, whose cut history may hide the one they share. Deepen the
    /// clone first.
    /// </summary>
    public string? MergeBase(string first, string second)
    {
        var result = TryRun("merge-base", "--end-of-options", first, second);
        var call = Call(["merge-base", first, second]);
        return result.ExitCode switch
        {
            0 => result.StandardOutput.Trim(),
            1 when IsShallow() => throw new GitException(
                $"{call} cannot tell: {Path} is a shallow clone, whose history may stop before the commit they share.",
                call,
                result),
            1 => null,
            _ => throw new GitException(call, result),
        };
    }

    /// <summary>
    /// Whether <paramref name="ancestor"/> is <paramref name="descendant"/> or one of its
    /// ancestors. Throws when git cannot tell: when either commit is missing, or when the answer
    /// is no in a shallow clone, whose cut history may hide the path between them. Deepen the
    /// clone first, as far as the API says the ancestor is.
    /// </summary>
    public bool IsAncestor(string ancestor, string descendant)
    {
        var result = TryRun("merge-base", "--is-ancestor", "--end-of-options", ancestor, descendant);
        var call = Call(["merge-base", "--is-ancestor", ancestor, descendant]);
        return result.ExitCode switch
        {
            0 => true,
            1 when IsShallow() => throw new GitException(
                $"{call} cannot tell: {Path} is a shallow clone, whose history may stop before the path between them.",
                call,
                result),
            1 => false,
            _ => throw new GitException(call, result),
        };
    }

    // --- diff -------------------------------------------------------------------------------------

    /// <summary>
    /// The files that differ between two revisions, such as <c>a..b</c>, or <c>a...b</c> to
    /// compare from their merge base, optionally only under <paramref name="paths"/>. A renamed
    /// file is listed as its old and new paths.
    /// </summary>
    public IReadOnlyList<string> ChangedFiles(string revisions, params string[] paths)
    {
        // NUL-separated, so no file name is quoted or split.
        var result = TryRun(["diff", "--name-only", "--no-renames", "-z", "--end-of-options", revisions, "--", .. paths]);
        return result.Succeeded
            ? result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : throw new GitException(Call(["diff", "--name-only", revisions, "--", .. paths]), result);
    }

    // --- fetch ------------------------------------------------------------------------------------

    /// <summary>
    /// Fetches <paramref name="refspecs"/>, such as a commit or <c>+refs/heads/main:refs/remotes/origin/main</c>,
    /// from <paramref name="remote"/>. <paramref name="depth"/> deepens or limits a shallow
    /// clone's history; tags come only when <paramref name="tags"/> is true.
    /// </summary>
    public void Fetch(string remote, IEnumerable<string> refspecs, int? depth = null, bool tags = false)
    {
        List<string> arguments = ["fetch", "--quiet", tags ? "--tags" : "--no-tags"];
        if (depth is { } value)
        {
            arguments.Add(FormattableString.Invariant($"--depth={value}"));
        }

        // A remote such as --upload-pack=<command> would otherwise run that command.
        arguments.Add("--end-of-options");
        arguments.Add(remote);
        arguments.AddRange(refspecs);
        Run([.. arguments]);
    }

    // --- tag --------------------------------------------------------------------------------------

    /// <summary>
    /// The names of the tags that match <paramref name="pattern"/>, such as <c>v*</c>, and, when
    /// <paramref name="mergedInto"/> is given, that are reachable from that commit. They are in
    /// name order, whatever <c>tag.sort</c> the machine sets.
    /// </summary>
    public IReadOnlyList<string> Tags(string pattern, string? mergedInto = null) =>
        mergedInto is null
            ? Lines("tag", "--list", "--sort=refname", "--end-of-options", pattern)
            : Lines("tag", "--list", "--sort=refname", "--merged", mergedInto, "--end-of-options", pattern);

    /// <summary>
    /// The tags that match <paramref name="pattern"/>, each with the commit it points at, in name
    /// order. A tag of a tag is followed to its commit; a tag of a tree or blob is left out.
    /// </summary>
    public IReadOnlyList<GitTag> TagCommits(string pattern)
    {
        var tags = new List<GitTag>();
        foreach (var line in Lines("for-each-ref", "--sort=refname", "--format=%(refname:strip=2)%09%(objecttype)%09%(objectname)%09%(*objecttype)%09%(*objectname)", "--end-of-options", $"refs/tags/{pattern}"))
        {
            var fields = line.Split('\t');
            var commit = fields switch
            {
                // A lightweight tag names its commit; an annotated one's * fields peel it once.
                [_, "commit", var sha, ..] => sha,
                [_, _, _, "commit", var sha] => sha,
                // A tag of a tag, or of something that is not a commit.
                [var name, ..] => TryResolveCommit($"refs/tags/{name}"),
                _ => null,
            };
            if (commit is not null)
            {
                tags.Add(new GitTag(fields[0], commit));
            }
        }

        return tags;
    }

    /// <summary>
    /// Tags <paramref name="commit"/> as <paramref name="name"/> here, annotated with
    /// <paramref name="message"/> when one is given. Pushing it is the caller's.
    /// </summary>
    public void CreateTag(string name, string commit, string? message = null)
    {
        if (message is null)
        {
            Run("tag", "--end-of-options", name, commit);
        }
        else
        {
            Run("tag", "--annotate", "--message", message, "--end-of-options", name, commit);
        }
    }

    // --- worktree ---------------------------------------------------------------------------------

    /// <summary>
    /// Checks out <paramref name="commit"/>, detached, in a new worktree at
    /// <paramref name="worktreePath"/>, which a relative path places under this repository, and
    /// returns it. Remove it with <see cref="RemoveWorktree"/>,
    /// in a <c>finally</c>.
    /// </summary>
    public GitRepository AddWorktree(string worktreePath, string commit)
    {
        Run("worktree", "add", "--quiet", "--detach", "--end-of-options", worktreePath, commit);
        // git reads a relative path from this repository, not from the process's directory.
        return new GitRepository(_processes, System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, worktreePath)), _environment);
    }

    /// <summary>Removes a worktree this repository added, with any changes in it.</summary>
    public void RemoveWorktree(string worktreePath) => Run("worktree", "remove", "--force", "--end-of-options", worktreePath);

    private string Call(IEnumerable<string> arguments) => $"git -C {Path} {string.Join(' ', arguments)}";
}

/// <summary>
/// A <c>git</c> call that failed. <see cref="Exception.Message"/> names the call and quotes git,
/// such as <c>git -C repo fetch --quiet origin main failed with exit code 128: fatal: ...</c>.
/// </summary>
internal sealed class GitException : ToolException
{
    public GitException(string call, ProcessResult result)
        : base(Describe(call, result), result)
    {
        Call = call;
    }

    public GitException(string message, string call, ProcessResult result)
        : base(message, result)
    {
        Call = call;
    }

    /// <summary>The call, as <c>git -C &lt;path&gt; &lt;arguments&gt;</c>.</summary>
    public string Call { get; }
}
