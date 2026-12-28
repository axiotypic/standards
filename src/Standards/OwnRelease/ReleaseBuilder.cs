using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Standards.OwnRelease;

/// <summary>
/// Builds this repository's release commit and tag, and optionally publishes them.
/// </summary>
/// <remarks>
/// <para>
/// A tag's commit cannot contain its own SHA, so a release does not tag a commit on main. It makes
/// one commit whose parent is the main commit being released, in which every
/// <c>&lt;repository&gt;/&lt;path&gt;@main</c> reference in .github/workflows and actions names the
/// release's tag instead (<see cref="WorkflowReferences"/>), and tags that commit <c>vX.Y.Z</c>.
/// Tags cannot move or be deleted, so <c>@vX.Y.Z</c> inside the release always resolves to the
/// release itself, and the commit stays reachable. The commit also adds eng/data/release.json: the
/// version, its source and every earlier release's tag and commit, which check-agent-standards
/// reads to refuse a pin that is no release.
/// </para>
/// <para>
/// Before it builds anything it checks that the version is <c>X.Y.Z</c>, its tag does not exist, and
/// it is above every existing release; that the source commit is on origin's main branch and
/// descends from the previous release; that the required check, if any, passed on the source
/// commit; and that every self-reference uses <c>@main</c> and names an action or workflow that
/// exists. After building the commit, it checks that undoing the rewrite gives back each source file
/// exactly. It builds the commit in a temporary worktree, so the checkout is left alone.
/// </para>
/// <para>
/// It publishes only with the token of the App standards.json names, because the tag rulesets let
/// no other create a tag. The slug that says which App a token is from comes with the token, so
/// asking for it stops a release set up with another App before anything is pushed.
/// </para>
/// </remarks>
internal sealed partial class ReleaseBuilder(IProcessRunner processes, GitHubActions actions, TextWriter log)
{
    /// <summary>The release record's path in a release commit. Only a release commit carries it.</summary>
    public const string ManifestPath = "eng/data/release.json";

    internal sealed record Request(
        string Version,
        string Source,
        string RepoRoot,
        string Branch,
        string Repository,
        string RequiredCheck,
        string ExpectedTree,
        bool Publish,
        string App,
        string ReleaseApp);

    internal sealed record Result(string Tag, string Version, string Source, string Commit, string Tree, string PreviousTag, bool Prerelease, bool Published);

    public Result Build(Request request)
    {
        var version = ReleaseVersion.FromText(request.Version)
            ?? throw new ReleaseException($"'{request.Version}' is not a release version such as 0.2.0.");
        var tag = version.Tag;
        if (request.ExpectedTree.Length > 0 && !CommitId.IsFull(request.ExpectedTree))
        {
            throw new ReleaseException($"'{request.ExpectedTree}' is not a full tree ID, of 40 or 64 characters.");
        }

        if (request.Publish && !string.Equals(request.App, request.ReleaseApp, StringComparison.Ordinal))
        {
            throw new ReleaseException($"--app is '{request.App}', but standards.json's release App is '{request.ReleaseApp}'. Publish with that App's token: only it may create a tag.");
        }

        if (!Repository().IsMatch(request.Repository))
        {
            throw new ReleaseException($"'{request.Repository}' is not a repository, as owner/name.");
        }

        var branch = request.Branch;
        var git = new GitRepository(processes, new GitRepository(processes, Path.GetFullPath(request.RepoRoot)).TopLevel());
        var sourceCommit = git.TryResolveCommit(request.Source)
            ?? throw new ReleaseException($"{request.Source} is not a commit in {git.Path}.");

        // A tag that already exists is either this release, published by an earlier attempt, or a
        // mistake. Re-running a failed publish must not fail at the push it already made.
        var existing = git.TryResolveCommit($"refs/tags/{tag}") is not null;
        string? tagCommit = null;
        string? tagTree = null;
        if (existing)
        {
            tagCommit = git.Run("rev-parse", $"refs/tags/{tag}^{{commit}}");
            var tagParent = git.Run("rev-parse", $"{tagCommit}^1");
            tagTree = git.Run("rev-parse", $"{tagCommit}^{{tree}}");
            if (request.ExpectedTree.Length == 0 || tagParent != sourceCommit || tagTree != request.ExpectedTree)
            {
                throw new ReleaseException($"{tag} already exists, at {tagCommit}. Choose a version above it.");
            }

            log.WriteLine($"{tag} already points at the release commit {tagCommit} for {sourceCommit}.");
        }
        else
        {
            if (git.TryResolveCommit($"refs/remotes/origin/{branch}") is null)
            {
                throw new ReleaseException($"origin/{branch} is not fetched. Check out with full history.");
            }

            if (!ReleaseTags.Ancestor(git, sourceCommit, $"refs/remotes/origin/{branch}"))
            {
                throw new ReleaseException($"{sourceCommit} is not on origin/{branch}. Releases are cut from {branch}.");
            }
        }

        // Every release so far, by version.
        var releases = ReleaseTags.All(git).Where(release => release.Tag != tag).ToList();
        var previous = releases.Count > 0 ? releases[^1] : null;
        if (!existing && previous is not null)
        {
            if (version.CompareTo(previous.Version) <= 0)
            {
                throw new ReleaseException($"{tag} is not above the latest release, {previous.Tag}.");
            }

            // The previous release is either a main commit, as v0.1.0 is, or a release commit whose
            // first parent is one. Either way its source must be in this release's history.
            var previousSource = ReleaseTags.Source(git, previous.Tag, sourceCommit);
            if (!ReleaseTags.Ancestor(git, previousSource, sourceCommit))
            {
                throw new ReleaseException($"{sourceCommit} does not contain {previous.Tag}'s source, {previousSource}.");
            }
        }

        if (request.RequiredCheck.Length > 0 && !existing)
        {
            RequirePassed(request.Repository, sourceCommit, request.RequiredCheck);
        }

        var built = BuildCommit(git, request, tag, version, sourceCommit, releases, existing ? tagCommit : null, existing ? tagTree : null);

        if (request.ExpectedTree.Length > 0 && built.Tree != request.ExpectedTree)
        {
            throw new ReleaseException($"The release commit's tree is {built.Tree}, but the checked release built {request.ExpectedTree}. Release again.");
        }

        var published = existing;
        if (!existing)
        {
            git.Run("tag", tag, built.Commit);
        }

        var prerelease = version.Major == 0;
        if (request.Publish)
        {
            Publish(git, request.Repository, tag, previous, prerelease, existing);
            published = true;
        }

        var previousTag = previous?.Tag ?? string.Empty;
        var summary = new List<string>
        {
            $"## {tag}",
            string.Empty,
            "| Item | Value |",
            "| --- | --- |",
            $"| Source on {branch} | `{sourceCommit}` |",
            $"| Release commit | `{built.Commit}` |",
            $"| Tree | `{built.Tree}` |",
            $"| Previous release | {(previousTag.Length > 0 ? $"`{previousTag}`" : "none")} |",
            $"| Pre-release | {(prerelease ? "True" : "False")} |",
            $"| Published | {(published ? "True" : "False")} |",
            string.Empty,
            $"Callers pin `{built.Commit} # {tag}`.",
        };
        if (built.Rewritten is { } rewritten)
        {
            var files = string.Join(", ", rewritten.Select(file => $"`{file}`"));
            var references = rewritten.Count == 0
                ? "This repository refers to itself nowhere, so nothing was rewritten."
                : string.Create(CultureInfo.InvariantCulture, $"Rewrote {built.References} references in {rewritten.Count} files: {files}.");
            summary.AddRange([string.Empty, $"{references} Added `{ManifestPath}`."]);
        }

        WriteResult(
            [
                ("tag", tag),
                ("version", version.ToString()),
                ("source", sourceCommit),
                ("commit", built.Commit),
                ("tree", built.Tree),
                ("previous-tag", previousTag),
                ("prerelease", prerelease ? "true" : "false"),
                ("published", published ? "true" : "false"),
            ],
            summary,
            actions,
            log);
        return new Result(tag, version.ToString(), sourceCommit, built.Commit, built.Tree, previousTag, prerelease, published);
    }

    /// <summary>
    /// Logs each output as <c>name: value</c>, writes them as step outputs, and appends the summary.
    /// An output is one line, so a value with a line break is refused.
    /// </summary>
    internal static void WriteResult(IReadOnlyList<(string Name, string Value)> outputs, IReadOnlyList<string> summary, GitHubActions actions, TextWriter log)
    {
        foreach (var (name, value) in outputs)
        {
            if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                throw new ReleaseException($"Output {name} contains a line break.");
            }

            log.WriteLine($"{name}: {value}");
        }

        actions.SetOutputs([.. outputs]);
        actions.AppendSummary(string.Join('\n', summary));
    }

    private sealed record Built(string Commit, string Tree, IReadOnlyList<string>? Rewritten, int References);

    /// <summary>Builds and checks the release commit in a temporary worktree, or checks the existing one.</summary>
    private static Built BuildCommit(GitRepository git, Request request, string tag, ReleaseVersion version, string sourceCommit, IReadOnlyList<ReleaseTag> releases, string? tagCommit, string? tagTree)
    {
        var worktreePath = Path.Combine(Path.GetTempPath(), $"release-{Guid.NewGuid():N}");
        var worktree = git.AddWorktree(worktreePath, sourceCommit);
        try
        {
            var problems = WorkflowReferences.Problems(worktreePath, request.Repository, "main");
            if (problems.Count > 0)
            {
                throw new ReleaseException($"The source does not follow the self-reference convention:\n{string.Join('\n', problems)}");
            }

            var changed = new List<string>();
            var references = 0;
            foreach (var file in WorkflowReferences.Files(worktreePath))
            {
                var path = Path.Combine(worktreePath, file);
                var original = File.ReadAllText(path, WorkflowReferences.Utf8);
                var rewritten = WorkflowReferences.Convert(original, tag, request.Repository);
                if (rewritten == original)
                {
                    continue;
                }

                var restored = WorkflowReferences.Convert(rewritten, "main", request.Repository, from: tag);
                if (restored != original)
                {
                    throw new ReleaseException($"Rewriting {file} changed more than its self-references.");
                }

                File.WriteAllText(path, rewritten, WorkflowReferences.Utf8);
                changed.Add(file);
                references += WorkflowReferences.Count(rewritten, request.Repository);
            }

            // The releases up to this one, which check-agent-standards reads: a caller's pin must be
            // one of them, or this release's own commit, which it cannot record.
            var manifest = Path.Combine(worktreePath, ManifestPath);
            if (File.Exists(manifest))
            {
                throw new ReleaseException($"The source has {ManifestPath}, which only a release commit carries. Remove it from {request.Branch}.");
            }

            var record = new ReleaseRecord
            {
                Comment = $"Written by standards release create into release {tag} only. check-agent-standards reads it to refuse a pin of {request.Repository} that is not a release's commit.",
                Version = version.ToString(),
                Source = sourceCommit,
                Releases = releases
                    .OrderByDescending(release => release.Version)
                    .Select(release => new ReleaseRecordEntry { Tag = release.Tag, Commit = git.Run("rev-parse", $"refs/tags/{release.Tag}^{{commit}}") })
                    .ToList(),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            File.WriteAllText(manifest, Record(record), WorkflowReferences.Utf8);
            changed.Add(ManifestPath);

            var remaining = WorkflowReferences.Problems(worktreePath, request.Repository, tag);
            if (remaining.Count > 0)
            {
                throw new ReleaseException($"The release commit still has references that are not {tag}:\n{string.Join('\n', remaining)}");
            }

            string commit;
            string tree;
            IReadOnlyList<string>? rewrittenFiles = null;
            if (tagCommit is not null)
            {
                commit = tagCommit;
                tree = tagTree!;
            }
            else
            {
                foreach (var file in changed)
                {
                    worktree.Run("add", "--", file);
                }

                var message = string.Join('\n', $"chore(release): {tag}", string.Empty, $"Pins this repository's references to its own actions and workflows to {tag}.", string.Empty, $"Release-Source: {sourceCommit}");
                worktree.Run("commit", "--quiet", "--allow-empty", "--no-verify", "-m", message);
                commit = worktree.Run("rev-parse", "HEAD");
                tree = git.Run("rev-parse", $"{commit}^{{tree}}");
                rewrittenFiles = changed.Where(file => file != ManifestPath).ToList();
            }

            // Check the commit itself: its only parent is the source, and it changes only the files
            // rewritten above.
            var parents = git.Run("rev-list", "--parents", "-n", "1", commit).Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
            if (parents.Count != 1 || parents[0] != sourceCommit)
            {
                throw new ReleaseException($"The release commit {commit} does not have {sourceCommit} as its only parent.");
            }

            var diff = string.Join(", ", git.Lines("diff", "--name-only", sourceCommit, commit).Order(PowerShellNameOrder.Instance));
            if (diff != string.Join(", ", changed.Order(PowerShellNameOrder.Instance)))
            {
                throw new ReleaseException($"The release commit changes '{diff}', not just the rewritten files.");
            }

            return new Built(commit, tree, rewrittenFiles, references);
        }
        finally
        {
            git.RemoveWorktree(worktreePath);
        }
    }

    /// <summary>The release record's text: indented by two spaces, with LF line breaks and a final one.</summary>
    internal static string Record(ReleaseRecord record) =>
        JsonSerializer.Serialize(record, ReleaseRecordJson.Indented.ReleaseRecord).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    private void RequirePassed(string repository, string commit, string check)
    {
        var latest = CheckRuns.Latest(new GitHubCli(processes), repository, commit, check)
            ?? throw new ReleaseException($"{check} has not run on {commit}. Wait for CI on main to finish, then release again.");
        if (latest.Status != "completed")
        {
            throw new ReleaseException($"{check} is still {latest.Status} on {commit}. Wait for it to finish, then release again.");
        }

        if (latest.Conclusion != "success")
        {
            throw new ReleaseException($"{check} concluded '{latest.Conclusion}' on {commit}. Release a commit whose CI passed.");
        }
    }

    /// <summary>Pushes the tag to origin and creates the GitHub release with gh, each unless it exists.</summary>
    private void Publish(GitRepository git, string repository, string tag, ReleaseTag? previous, bool prerelease, bool existing)
    {
        // Configuration from the environment reaches only the push, and keeps the credential out of
        // every command line.
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        var token = actions.Variable("RELEASE_TOKEN");
        if (token.Length > 0)
        {
            var server = actions.Variable("GITHUB_SERVER_URL") is { Length: > 0 } url ? url.TrimEnd('/') : "https://github.com";
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{token}"));
            actions.Mask(basic);
            environment["GIT_CONFIG_COUNT"] = "1";
            environment["GIT_CONFIG_KEY_0"] = $"http.{server}/.extraheader";
            environment["GIT_CONFIG_VALUE_0"] = $"AUTHORIZATION: basic {basic}";
        }

        if (!existing)
        {
            new GitRepository(processes, git.Path, environment).Run("push", "--quiet", "origin", $"refs/tags/{tag}:refs/tags/{tag}");
            log.WriteLine($"Pushed {tag}.");
        }

        var github = new GitHubCli(processes);
        var exists = true;
        try
        {
            github.Run("release", "view", tag, "--repo", repository, "--json", "tagName");
        }
        catch (GitHubException)
        {
            exists = false;
        }

        if (exists)
        {
            log.WriteLine($"The GitHub release {tag} already exists.");
            return;
        }

        List<string> arguments = ["release", "create", tag, "--repo", repository, "--verify-tag", "--title", tag, "--generate-notes"];
        if (previous is not null)
        {
            arguments.AddRange(["--notes-start-tag", previous.Tag]);
        }

        if (prerelease)
        {
            arguments.Add("--prerelease");
        }

        try
        {
            github.Run([.. arguments]);
        }
        catch (GitHubException exception)
        {
            throw new ReleaseException($"Could not create the GitHub release {tag}. {exception.Message}");
        }

        log.WriteLine($"Created the GitHub release {tag}.");
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex Repository();
}

/// <summary>A release commit's eng/data/release.json.</summary>
internal sealed class ReleaseRecord
{
    [JsonPropertyName("_comment")]
    public string Comment { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    /// <summary>Every earlier release, newest first.</summary>
    [JsonPropertyName("releases")]
    public List<ReleaseRecordEntry> Releases { get; set; } = [];
}

/// <summary>An earlier release: its tag and the commit it names.</summary>
internal sealed class ReleaseRecordEntry
{
    [JsonPropertyName("tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonPropertyName("commit")]
    public string Commit { get; set; } = string.Empty;
}

/// <summary>The release record's JSON: indented, and with characters as they are, since the file is never HTML.</summary>
[JsonSerializable(typeof(ReleaseRecord))]
internal sealed partial class ReleaseRecordJson : JsonSerializerContext
{
    public static ReleaseRecordJson Indented { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
