using System.Text.RegularExpressions;
using Standards.Tiers;
using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// A source history of acme-org/standards releases, each built on a <c>main</c> commit and marked
/// with its <c>Release-Source:</c> trailer, as the release workflow makes them: v1.0.0 with two
/// actions, check-agent-standards, which reaches a shared helper through <c>../</c>, and other, which
/// uses leaf <c>@main</c>; v1.0.1 changes only the README; v1.0.2 changes leaf; v1.0.3 the helper.
/// </summary>
public abstract class ReleaseHistory : IDisposable
{
    protected ReleaseHistory(string format)
    {
        Format = format;
        Repository = new TemporaryGitRepository(format);
        Releases["v1.0.0"] = Release("v1.0.0",
            ("actions/check-agent-standards/action.yml", "runs:\n  steps:\n    - run: '& \"$env:GITHUB_ACTION_PATH/../_shared/helper.ps1\"'\n"),
            ("actions/_shared/helper.ps1", "'one'\n"),
            ("actions/other/action.yml", "runs:\n  steps:\n    - uses: acme-org/standards/actions/leaf@main\n"),
            ("actions/leaf/action.yml", "runs: one\n"),
            ("actions/cli/action.yml", "run: ../_shared/Get-StandardsSdk.ps1\nrun: ../_shared/Invoke-Standards.ps1\n"),
            Script("actions/_shared/Get-StandardsSdk.ps1"),
            Script("actions/_shared/Invoke-Standards.ps1"),
            ("README.md", "One.\n"));
        Releases["v1.0.1"] = Release("v1.0.1", ("README.md", "Two.\n"));
        Releases["v1.0.2"] = Release("v1.0.2", ("actions/leaf/action.yml", "runs: two\n"));
        Releases["v1.0.3"] = Release("v1.0.3", ("actions/_shared/helper.ps1", "'two'\n"));
        Releases["v1.0.4"] = Release("v1.0.4", ("src/Standards/Command.cs", "// CLI change\n"));
        Releases["v1.0.5"] = Release("v1.0.5", ("src/Standards.Tests/CommandTests.cs", "// Test change\n"));
        Releases["v1.0.6"] = Release("v1.0.6", ("standards.json", "{}\n"));
        Releases["v1.0.7"] = Release("v1.0.7", ("src/global.json", "{}\n"));
    }

    /// <summary>The object format of the releases' commits.</summary>
    public string Format { get; }

    public TemporaryGitRepository Repository { get; }

    /// <summary>Each release's commit, by tag.</summary>
    public Dictionary<string, string> Releases { get; } = [];

    public void Dispose() => Repository.Dispose();

    /// <summary>This repository's own script, so that the paths it names are the ones the sync meets.</summary>
    private static (string Path, string Text) Script(string path) => (path, File.ReadAllText(Path.Combine(RepositoryFiles.Root, path)));

    private string Release(string version, params (string Path, string Text)[] files)
    {
        var main = Repository.Commit($"main for {version}", files);
        Repository.Git("commit", "--quiet", "--allow-empty", "--no-verify", "-m", $"chore(release): {version}\n\nRelease-Source: {main}");
        Repository.Git("tag", version);
        return Repository.Git("rev-parse", "HEAD");
    }
}

public sealed class ReleaseHistorySha1() : ReleaseHistory(ObjectFormat.Sha1);

public sealed class ReleaseHistorySha256() : ReleaseHistory(ObjectFormat.Sha256);

/// <summary>
/// Whether a release changes more than its labels, with real git, and
/// <c>publish</c>, which opens no pull request when it does not, with real git and a
/// fake gh.
/// </summary>
public abstract class PublishTests : IDisposable
{
    private const string Source = "acme-org/standards";
    private const string ListCall = "pr list --repo acme-org/a --head acme-org-standards/agent-standards --state open --json number --jq .[0].number // empty";
    private readonly ReleaseHistory _history;
    private readonly TemporaryGitRepository _origin = new();
    private readonly TemporaryGitRepository _target;
    private readonly FakeGitHub _gh = new(otherTools: IsolatedProcessRunner.Instance);

    protected PublishTests(ReleaseHistory history)
    {
        _history = history;
        _origin.Commit("empty");
        _target = _origin.ShallowClone(_origin.Git("rev-parse", "HEAD"));
        _target.Git("switch", "--quiet", "-c", "main");
        Write(Path.Combine(_target.Path, "AGENTS.md"), "# Agent instructions\n\nRepository rules.\n");
        Write(Path.Combine(_target.Path, AgentText.OptionsPath), PrefixOnly);
        Synced(Shared, _target.Path, "v1.0.0", insertBlock: true);
        SetPins(_history.Releases["v1.0.0"], "v1.0.0");
        _target.Git("add", "--all");
        _target.Git("commit", "--quiet", "--no-verify", "-m", "adopt");
        _gh.On(Regex.Escape(ListCall), GhAnswer.Text(string.Empty))
            .On(@"pr create .*", GhAnswer.Text("https://github.com/acme-org/a/pull/1\n"))
            .On(@"pr edit .*", GhAnswer.Nothing);
    }

    public void Dispose()
    {
        _origin.Dispose();
    }

    private void SetPins(string commit, string version) =>
        Write(Path.Combine(_target.Path, ".github/workflows/ci.yml"), $"jobs:\n  check:\n    steps:\n      - uses: acme-org/standards/actions/check-agent-standards@{commit} # {version}\n      - uses: acme-org/standards/actions/other@{commit} # {version}\n");

    /// <summary>Copies the tier and raises the pins at <paramref name="version"/>, as the workflow does, and returns what is more than labels.</summary>
    private IReadOnlyList<SyncChange> Take(string version)
    {
        Synced(Shared, _target.Path, version);
        SetPins(_history.Releases[version], version);
        return Changes();
    }

    private (int Exit, FakeJob Job) Publish(string version, bool dryRun = false, bool withHistory = true)
    {
        var job = new FakeJob();
        List<string> arguments = ["publish", "--target-root", _target.Path, "--repository", "acme-org/a", "--base", "main", "--version", version, "--author", "agent-sync[bot]", "--dry-run", dryRun ? "true" : "false"];
        if (withHistory)
        {
            arguments.AddRange(["--source-repository", _history.Repository.Path]);
        }

        return (job.Run(_gh, [.. arguments]), job);
    }

    private IReadOnlyList<SyncChange> Changes() =>
        SyncPublish.Changes(IsolatedProcessRunner.Instance, _target.Path, [new(Source, _history.Repository.Path)]);

    /// <summary>An organisation whose own tier is in another repository, whose sync also raises this one's pins.</summary>
    [Fact]
    public void With_a_second_source_each_pin_is_compared_in_its_own_repositorys_history()
    {
        const string Hub = "acme-org/hub";
        var settings = Path.Combine(_target.Path, "..", $"{Guid.NewGuid():N}.json");
        File.WriteAllText(settings, File.ReadAllText(RepositoryFiles.Settings).Replace($"\"{Source}\"", $"\"{Hub}\"", StringComparison.Ordinal));
        string[] publish = ["publish", "--settings", settings, "--target-root", _target.Path, "--repository", "acme-org/a", "--base", "main", "--version", "v2.0.0", "--author", "agent-sync[bot]"];
        string[] sources = ["--source-repository", _history.Repository.Path, "--other-source", $"{Source}={_history.Repository.Path}"];
        try
        {
            Take("v1.0.1");
            using var job = new FakeJob();
            Assert.Equal(0, job.Run(_gh, [.. publish, .. sources]));
            Assert.Contains("Only the release's labels change", job.Summary, StringComparison.Ordinal);
            Assert.Empty(_gh.Calls);

            using var alone = new FakeJob();
            Assert.Equal(0, alone.Run(_gh, [.. publish, "--source-repository", _history.Repository.Path, "--dry-run", "true"]));
            Assert.Contains("`.github/workflows/ci.yml`: changed", alone.Summary, StringComparison.Ordinal);

            Take("v1.0.2");
            using var changed = new FakeJob();
            var body = string.Empty;
            _gh.On(@"pr create .*", call =>
            {
                body = File.ReadAllText(call.Arguments[^1]);
                return GhAnswer.Text("https://github.com/acme-org/a/pull/1\n");
            });
            Assert.Equal(0, changed.Run(_gh, [.. publish, .. sources]));
            Assert.Contains("`.github/workflows/ci.yml`: actions/other changed", changed.Summary, StringComparison.Ordinal);
            Assert.Contains($"[{Hub} `v2.0.0`](https://github.com/{Hub}/releases/tag/v2.0.0) and [{Source}](https://github.com/{Source}): their blocks", body, StringComparison.Ordinal);
            Assert.Contains($"moves the `{Hub}` and `{Source}` pins under `.github` to the same releases", body, StringComparison.Ordinal);
            Assert.Contains($"[{Hub}](https://github.com/{Hub}) or [{Source}](https://github.com/{Source}), not here", body, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(settings);
        }
    }

    [Theory]
    [InlineData("acme-org/b", "is not owner/name=<checkout>")]
    [InlineData("acme-org/b=", "is not owner/name=<checkout>")]
    [InlineData("b=/tmp", "is not owner/name=<checkout>")]
    [InlineData("Acme-Org/standards=/tmp", "twice, or the repository of the settings")]
    public void A_second_source_that_is_not_one_is_refused(string value, string fragment)
    {
        using var job = new FakeJob();
        string[] publish = ["publish", "--target-root", _target.Path, "--repository", "acme-org/a", "--base", "main", "--version", "v1.0.0", "--author", "agent-sync[bot]", "--other-source", value];

        Assert.Equal(1, job.Run(_gh, publish));
        Assert.Contains("--other-source needs --source-repository", job.Log.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, job.Run(_gh, [.. publish, "--source-repository", _history.Repository.Path]));
        Assert.Contains(fragment, job.Log.ToString(), StringComparison.Ordinal);
        Assert.Empty(_gh.Calls);
    }

    private static string Describe(IEnumerable<SyncChange> changes) => string.Join("; ", changes.Select(change => $"{change.Path}: {change.Reason}"));

    [Fact]
    public void A_release_that_changes_no_copy_and_no_pinned_action_is_labels_only_and_opens_no_pull_request()
    {
        var changes = Take("v1.0.1");

        Assert.True(_target.Git("status", "--porcelain").Split('\n').Length > 2, "A new release should relabel the copies, synced.json and the pins.");
        Assert.True(changes.Count == 0, Describe(changes));
        var (exit, job) = Publish("v1.0.1");
        using (job)
        {
            Assert.Equal(0, exit);
            Assert.Contains("Only the release's labels change, so there is no pull request: no copy differs, and no pinned action changed since the pinned release.", job.Summary, StringComparison.Ordinal);
        }

        Assert.Equal("main", _target.Git("branch", "--show-current"));
        Assert.Empty(_gh.Calls);
    }

    [Fact]
    public void A_pin_to_an_action_whose_same_repository_action_changed_counts()
    {
        var changes = Take("v1.0.2");

        var change = Assert.Single(changes);
        Assert.Equal((".github/workflows/ci.yml", "actions/other changed"), (change.Path, change.Reason));
        var (exit, job) = Publish("v1.0.2", dryRun: true);
        using (job)
        {
            Assert.Equal(0, exit);
            Assert.Matches(@"These change more than the labels:\s+- `\.github/workflows/ci\.yml`: actions/other changed", job.Summary);
            Assert.Contains("Dry run: nothing pushed.", job.Summary, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_pin_to_an_action_whose_relative_helper_changed_counts()
    {
        Assert.Single(Take("v1.0.3"), change => change.Reason == "actions/check-agent-standards changed");
    }

    [Fact]
    public void A_copy_whose_text_changes_or_an_added_file_counts()
    {
        Take("v1.0.1");
        File.AppendAllText(Path.Combine(_target.Path, "docs/agents/conventions.md"), "A new rule.\n");
        Write(Path.Combine(_target.Path, ".github/ISSUE_TEMPLATE/bug.yml"), "name: Bug\n");

        var changes = Changes();

        Assert.Equal(["added", "changed"], changes.Select(change => change.Reason).Order(StringComparer.Ordinal));
        Assert.Contains(changes, change => change == new SyncChange("docs/agents/conventions.md", "changed"));
    }

    [Theory]
    [InlineData("v1.0.3", "v1.0.4", true)]
    [InlineData("v1.0.4", "v1.0.5", false)]
    [InlineData("v1.0.5", "v1.0.6", true)]
    [InlineData("v1.0.6", "v1.0.7", true)]
    public void An_action_that_runs_the_tool_tracks_its_source_and_not_its_tests(string from, string to, bool changed)
    {
        var workflow = Path.Combine(_target.Path, ".github/workflows/ci.yml");
        Write(workflow, $"uses: acme-org/standards/actions/cli@{_history.Releases[from]} # {from}\n");
        _target.Git("commit", "--quiet", "--all", "-m", "pin CLI");
        Write(workflow, $"uses: acme-org/standards/actions/cli@{_history.Releases[to]} # {to}\n");

        var changes = Changes();
        Assert.Equal(changed ? 1 : 0, changes.Count);
    }

    [Fact]
    public void A_path_with_spaces_is_compared_using_its_git_name()
    {
        var file = Path.Combine(_target.Path, "guide with spaces.md");
        Write(file, "old");
        _target.Git("add", "guide with spaces.md");
        _target.Git("commit", "--quiet", "-m", "guide");
        Write(file, "new");

        Assert.Equal([new SyncChange("guide with spaces.md", "changed")],
            Changes());
    }

    [Fact]
    public void A_deleted_file_counts()
    {
        File.Delete(Path.Combine(_target.Path, "docs/agents/conventions.md"));

        Assert.Equal([new SyncChange("docs/agents/conventions.md", "deleted")], Changes());
    }

    [Fact]
    public void A_pin_from_a_commit_the_history_lacks_counts()
    {
        SetPins(ObjectFormat.Id(_history.Format, 'f'), "v0.9.0");
        _target.Git("commit", "--quiet", "--no-verify", "--all", "-m", "unknown pin");
        SetPins(_history.Releases["v1.0.1"], "v1.0.1");

        var change = Assert.Single(Changes());
        Assert.Contains("history lacks", change.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Publishing_with_no_changes_commits_nothing()
    {
        var head = _target.Git("rev-parse", "HEAD");

        var (exit, job) = Publish("v1.0.0", withHistory: false);

        using (job)
        {
            Assert.Equal(0, exit);
            Assert.Equal("acme-org/a already has the agent standards at v1.0.0.\n", job.Summary);
        }

        Assert.Equal(head, _target.Git("rev-parse", "HEAD"));
        Assert.Empty(_gh.Calls);
    }

    [Fact]
    public void A_dry_run_reports_the_changes_and_neither_commits_pushes_nor_calls_gh()
    {
        File.AppendAllText(Path.Combine(_target.Path, "AGENTS.md"), "More.\n");

        var (exit, job) = Publish("v1.0.0", dryRun: true, withHistory: false);

        using (job)
        {
            Assert.Equal(0, exit);
            Assert.Equal("acme-org/a changes at v1.0.0:\n\n- `AGENTS.md`\nDry run: nothing pushed.\n", job.Summary);
        }

        Assert.Equal("main", _target.Git("branch", "--show-current"));
        Assert.Empty(_gh.Calls);
    }

    [Fact]
    public void Publishing_force_pushes_the_sync_branch_and_opens_a_draft_pull_request()
    {
        File.AppendAllText(Path.Combine(_target.Path, "AGENTS.md"), "More.\n");

        var (exit, job) = Publish("v1.0.0", withHistory: false);

        using (job)
        {
            Assert.Equal(0, exit);
            Assert.EndsWith("Opened https://github.com/acme-org/a/pull/1.\n", job.Summary, StringComparison.Ordinal);
        }

        Assert.Equal(_target.Git("rev-parse", "HEAD"), _origin.Git("rev-parse", "refs/heads/acme-org-standards/agent-standards"));
        Assert.Equal("ci: take acme-org/standards v1.0.0 and its shared standards", _target.Git("log", "-1", "--format=%s"));
        Assert.Equal("agent-sync[bot] <agent-sync[bot]@users.noreply.github.com>", _target.Git("log", "-1", "--format=%an <%ae>"));
        var create = Assert.Single(_gh.Calls, call => call.Line.StartsWith("pr create", StringComparison.Ordinal));
        Assert.StartsWith("pr create --repo acme-org/a --draft --base main --head acme-org-standards/agent-standards --title ci: take acme-org/standards v1.0.0 and its shared standards --body-file ", create.Line, StringComparison.Ordinal);
        Assert.Empty(_gh.Unexpected);
    }

    [Fact]
    public void Another_owners_repository_is_refused_before_anything_is_read()
    {
        using var job = new FakeJob();

        var exit = job.Run(_gh, "publish", "--target-root", _target.Path, "--repository", "other-org/a", "--base", "main", "--version", "v1.0.0", "--author", "agent-sync[bot]");

        Assert.Equal(1, exit);
        Assert.Contains("'other-org/a' is not a repository of acme-org.", job.Log.ToString(), StringComparison.Ordinal);
        Assert.Empty(_gh.Calls);
    }

    [Fact]
    public void Publishing_updates_the_open_pull_request()
    {
        _gh.On(Regex.Escape(ListCall), GhAnswer.Text("7\n"));
        File.AppendAllText(Path.Combine(_target.Path, "AGENTS.md"), "More.\n");

        var (exit, job) = Publish("v1.0.0", withHistory: false);

        using (job)
        {
            Assert.Equal(0, exit);
            Assert.EndsWith("Updated acme-org/a#7.\n", job.Summary, StringComparison.Ordinal);
        }

        Assert.Single(_gh.Calls, call => call.Line.StartsWith("pr edit 7 --repo acme-org/a --title ", StringComparison.Ordinal));
        Assert.DoesNotContain(_gh.Calls, call => call.Line.StartsWith("pr create", StringComparison.Ordinal));
    }
}

public sealed class PublishSha1Tests(ReleaseHistorySha1 history) : PublishTests(history), IClassFixture<ReleaseHistorySha1>;

public sealed class PublishSha256Tests(ReleaseHistorySha256 history) : PublishTests(history), IClassFixture<ReleaseHistorySha256>;
