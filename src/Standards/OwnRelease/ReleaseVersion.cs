using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Standards.OwnRelease;

/// <summary>A release's version, such as 0.2.0, whose tag is <c>v0.2.0</c>.</summary>
internal sealed partial record ReleaseVersion(int Major, int Minor, int Patch) : IComparable<ReleaseVersion>
{
    public string Tag => $"v{this}";

    /// <summary>A tag such as <c>v0.2.0</c>, or null for any other text, a version without its <c>v</c> among them.</summary>
    public static ReleaseVersion? FromTag(string? text) => Parse(TagPattern().Match(text ?? string.Empty));

    /// <summary>A version such as <c>0.2.0</c> or <c>v0.2.0</c>, or null for any other text.</summary>
    public static ReleaseVersion? FromText(string? text) => Parse(TextPattern().Match(text ?? string.Empty));

    public ReleaseVersion NextPatch() => this with { Patch = Patch + 1 };

    public int CompareTo(ReleaseVersion? other) =>
        other is null ? 1
        : Major != other.Major ? Major.CompareTo(other.Major)
        : Minor != other.Minor ? Minor.CompareTo(other.Minor)
        : Patch.CompareTo(other.Patch);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    private static ReleaseVersion? Parse(Match match) =>
        match.Success
            ? new ReleaseVersion(
                int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups["patch"].Value, CultureInfo.InvariantCulture))
            : null;

    [GeneratedRegex(@"^v(?<major>0|[1-9]\d{0,8})\.(?<minor>0|[1-9]\d{0,8})\.(?<patch>0|[1-9]\d{0,8})$")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^v?(?<major>0|[1-9]\d{0,8})\.(?<minor>0|[1-9]\d{0,8})\.(?<patch>0|[1-9]\d{0,8})$")]
    private static partial Regex TextPattern();
}

/// <summary>A release tag and its version.</summary>
internal sealed record ReleaseTag(string Tag, ReleaseVersion Version);

/// <summary>The releases among a repository's tags, and the commits they name.</summary>
internal static class ReleaseTags
{
    /// <summary>Every <c>vX.Y.Z</c> tag in the repository, by version, lowest first.</summary>
    public static List<ReleaseTag> All(GitRepository git) =>
        git.Tags("v*")
            .Select(tag => ReleaseVersion.FromTag(tag) is { } version ? new ReleaseTag(tag, version) : null)
            .OfType<ReleaseTag>()
            .OrderBy(release => release.Version)
            .ToList();

    /// <summary>
    /// The main commit a release was made from: its tag's commit when that is in
    /// <paramref name="history"/>'s history, as v0.1.0's is, and otherwise the release commit's first
    /// parent.
    /// </summary>
    public static string Source(GitRepository git, string tag, string history)
    {
        var commit = git.Run("rev-parse", $"refs/tags/{tag}^{{commit}}");
        return Ancestor(git, commit, history) ? commit : git.Run("rev-parse", $"{commit}^1");
    }

    /// <summary>Whether <paramref name="ancestor"/> is in <paramref name="descendant"/>'s history; false for any failure.</summary>
    public static bool Ancestor(GitRepository git, string ancestor, string descendant) =>
        git.TryRun("merge-base", "--is-ancestor", "--end-of-options", ancestor, descendant).Succeeded;
}

/// <summary>
/// The latest run of a check, such as ci-required, on a commit, read from the check-runs API with
/// <c>gh</c>, which takes its token from <c>GH_TOKEN</c>.
/// </summary>
internal static class CheckRuns
{
    /// <summary><c>success</c>, another conclusion, the run's status while it runs, or <c>missing</c>.</summary>
    public static string State(GitHubCli github, string repository, string commit, string check) =>
        Latest(github, repository, commit, check) is not { } latest ? "missing"
        : latest.Status != "completed" ? latest.Status ?? string.Empty
        : latest.Conclusion ?? string.Empty;

    /// <summary>The latest run of the check on the commit, by when it started, or null when it has none.</summary>
    public static CheckRun? Latest(GitHubCli github, string repository, string commit, string check)
    {
        CheckRunList list;
        try
        {
            list = github.Get($"repos/{repository}/commits/{commit}/check-runs?check_name={Uri.EscapeDataString(check)}&per_page=100", ReleaseJson.Default.CheckRunList);
        }
        catch (GitHubException exception)
        {
            throw new ReleaseException($"Could not read the {check} check runs for {commit}. {exception.Message}");
        }

        return (list.CheckRuns ?? [])
            .OrderBy(run => DateTimeOffset.TryParse(run.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var started) ? started : DateTimeOffset.MinValue)
            .LastOrDefault();
    }
}

/// <summary>A commit's check runs, as the API answers.</summary>
internal sealed record CheckRunList([property: JsonPropertyName("check_runs")] List<CheckRun>? CheckRuns);

/// <summary>A check run's state.</summary>
internal sealed record CheckRun(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("conclusion")] string? Conclusion,
    [property: JsonPropertyName("started_at")] string? StartedAt);

[JsonSerializable(typeof(CheckRunList))]
internal sealed partial class ReleaseJson : JsonSerializerContext;
