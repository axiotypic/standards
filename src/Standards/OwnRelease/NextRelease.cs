using System.Globalization;
using System.Text.RegularExpressions;

namespace Standards.OwnRelease;

/// <summary>
/// Chooses what a release given no version releases: the newest commit on main whose required check
/// passed, and the version its Conventional Commit titles since the last release call for. The
/// release workflow builds that release with <see cref="ReleaseBuilder"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The previous release is the highest <c>vX.Y.Z</c> tag. Its source is its commit when that is
/// on main, as v0.1.0's is, and otherwise the release commit's first parent.</item>
/// <item>The candidates are the first-parent commits on origin/&lt;branch&gt; after that source, newest
/// first. With a required check, the newest one whose latest run of that check passed is released;
/// a newer commit still running or failing waits for the next run.</item>
/// <item>The version follows the titles from the source to that commit: <c>!</c> after the type or
/// scope, or a <c>BREAKING CHANGE:</c> footer, is a breaking change, <c>feat</c> a feature, and
/// anything else a fix. While the major version is 0, a breaking change or a feature raises the minor
/// version and anything else the patch. From 1.0.0 a breaking change raises the major version.</item>
/// </list>
/// </remarks>
internal sealed partial class NextRelease(IProcessRunner processes, GitHubActions actions, TextWriter log)
{
    internal sealed record Request(
        string RepoRoot,
        string Branch,
        string Repository,
        string RequiredCheck,
        int Limit);

    /// <summary>What was chosen: whether to release, the version and source, and why.</summary>
    internal sealed record Choice(bool Release, string Version, string Source, string PreviousTag, string Bump, string Reason);

    private sealed record Commit(string Sha, string Subject, string Body);

    public Choice Choose(Request request)
    {
        if (!Repository().IsMatch(request.Repository))
        {
            throw new ReleaseException($"'{request.Repository}' is not a repository, as owner/name.");
        }

        if (request.Limit is < 1 or > 200)
        {
            throw new ReleaseException(string.Create(CultureInfo.InvariantCulture, $"--limit must be from 1 to 200, not {request.Limit}."));
        }

        var git = new GitRepository(processes, Path.GetFullPath(request.RepoRoot));
        git = new GitRepository(processes, git.TopLevel());
        var branch = request.Branch;
        var tip = git.TryResolveCommit($"refs/remotes/origin/{branch}")
            ?? throw new ReleaseException($"origin/{branch} is not fetched. Check out with full history.");

        var releases = ReleaseTags.All(git);
        if (releases.Count == 0)
        {
            throw new ReleaseException("There is no vX.Y.Z release to follow. Release the first version by hand.");
        }

        var previous = releases[^1];
        var previousSource = ReleaseTags.Source(git, previous.Tag, tip);
        if (!ReleaseTags.Ancestor(git, previousSource, tip))
        {
            throw new ReleaseException($"origin/{branch} does not contain {previous.Tag}'s source, {previousSource}.");
        }

        var candidates = git.Lines("rev-list", "--first-parent", string.Create(CultureInfo.InvariantCulture, $"--max-count={request.Limit}"), tip, $"^{previousSource}");
        if (candidates.Count == 0)
        {
            return Write(
                new Choice(false, string.Empty, string.Empty, previous.Tag, string.Empty, $"nothing has merged to {branch} since {previous.Tag}"),
                ["## No release", string.Empty, $"Nothing has merged to {branch} since `{previous.Tag}`."]);
        }

        string? source = null;
        var waiting = new List<string>();
        var github = new GitHubCli(processes);
        foreach (var candidate in candidates)
        {
            if (request.RequiredCheck.Length == 0)
            {
                source = candidate;
                break;
            }

            var state = CheckRuns.State(github, request.Repository, candidate, request.RequiredCheck);
            if (state == "success")
            {
                source = candidate;
                break;
            }

            waiting.Add($"{candidate[..12]} ({request.RequiredCheck} {state})");
        }

        if (source is null)
        {
            var reason = $"no commit on {branch} since {previous.Tag} has passed {request.RequiredCheck} yet: {string.Join(", ", waiting)}";
            actions.Warning($"{reason}.", title: "No release");
            return Write(
                new Choice(false, string.Empty, string.Empty, previous.Tag, string.Empty, reason),
                ["## No release", string.Empty, $"No commit on {branch} since `{previous.Tag}` has passed {request.RequiredCheck} yet: {string.Join(", ", waiting)}."]);
        }

        // Unit and record separators keep titles and bodies apart, whatever they contain.
        var commits = git.Run("log", "--first-parent", "--format=%H%x1f%s%x1f%b%x1e", $"{previousSource}..{source}")
            .Split('\u001e')
            .Select(record => record.Trim('\n'))
            .Where(record => record.Length > 0)
            .Select(record => record.Split('\u001f'))
            .Select(parts => new Commit(parts[0], parts.Length > 1 ? parts[1] : string.Empty, parts.Length > 2 ? parts[2] : string.Empty))
            .ToList();

        var kind = Bump(commits);
        var current = previous.Version;
        var (next, bump) = current.Major == 0
            ? kind is "breaking" or "feature"
                ? (new ReleaseVersion(0, current.Minor + 1, 0), "minor")
                : (current.NextPatch(), "patch")
            : kind == "breaking" ? (new ReleaseVersion(current.Major + 1, 0, 0), "major")
            : kind == "feature" ? (new ReleaseVersion(current.Major, current.Minor + 1, 0), "minor")
            : (current.NextPatch(), "patch");

        var held = waiting.Count > 0 ? $"; newer commits wait: {string.Join(", ", waiting)}" : string.Empty;
        var newest = request.RequiredCheck.Length > 0 ? $"to pass {request.RequiredCheck}" : $"on {branch}";
        var choice = new Choice(
            true,
            next.ToString(),
            source,
            previous.Tag,
            bump,
            string.Create(CultureInfo.InvariantCulture, $"{commits.Count} commit(s) since {previous.Tag}, the newest {newest}{held}"));

        var summary = new List<string>
        {
            $"## v{next}",
            string.Empty,
            string.Create(CultureInfo.InvariantCulture, $"From `{source}`, {commits.Count} commit(s) since `{previous.Tag}`, a {bump} release."),
            string.Empty,
        };
        summary.AddRange(commits.Select(commit => $"- {commit.Subject}"));
        if (waiting.Count > 0)
        {
            summary.AddRange([string.Empty, $"Waiting for a later release: {string.Join(", ", waiting)}."]);
        }

        return Write(choice, summary);
    }

    /// <summary>
    /// <c>breaking</c> when any title has <c>!</c> after its type or scope or a body has a
    /// <c>BREAKING CHANGE:</c> footer, else <c>feature</c> when any is a <c>feat</c>, else <c>patch</c>.
    /// </summary>
    private static string Bump(IEnumerable<Commit> commits)
    {
        var bump = "patch";
        foreach (var commit in commits)
        {
            if (BreakingSubject().IsMatch(commit.Subject) || BreakingFooter().IsMatch(commit.Body))
            {
                return "breaking";
            }

            if (FeatureSubject().IsMatch(commit.Subject))
            {
                bump = "feature";
            }
        }

        return bump;
    }

    private Choice Write(Choice choice, IReadOnlyList<string> summary)
    {
        (string Name, string Value)[] outputs =
        [
            ("release", choice.Release ? "true" : "false"),
            ("version", choice.Version),
            ("source", choice.Source),
            ("previous-tag", choice.PreviousTag),
            ("bump", choice.Bump),
            ("reason", choice.Reason),
        ];
        ReleaseBuilder.WriteResult(outputs, summary, actions, log);
        return choice;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex Repository();

    [GeneratedRegex(@"^[A-Za-z]+(\([^)]*\))?!:")]
    private static partial Regex BreakingSubject();

    [GeneratedRegex(@"(?m)^BREAKING[ -]CHANGE:")]
    private static partial Regex BreakingFooter();

    [GeneratedRegex(@"^feat(\([^)]*\))?:")]
    private static partial Regex FeatureSubject();
}
