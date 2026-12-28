using System.Text;
using System.Text.Json.Nodes;
using Standards.OwnRelease;

namespace Standards.Tests.OwnRelease;

/// <summary>
/// <c>release create</c> builds a release commit on top of the source and tags it, refuses bad
/// versions and sources, checks the required check run, and publishes idempotently. git runs against
/// a temporary repository and a bare origin; gh is a fake.
/// </summary>
public abstract class ReleaseCreateTests : IDisposable
{
    private const string App = "acme-org-release";

    private const string Action = """
        name: Inner
        description: Uses another action from this repository.
        runs:
          using: composite
          steps:
            - uses: acme-org/standards/actions/leaf@main
            - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1

        """;

    private const string Leaf = """
        name: Leaf
        description: Uses nothing.
        runs:
          using: composite
          steps:
            - shell: pwsh
              run: Write-Host leaf

        """;

    private const string Shared = "name: shared\r\non:\r\n  workflow_call:\r\njobs:\r\n  build:\r\n    runs-on: ubuntu-slim\r\n    steps:\r\n      - uses: \"acme-org/standards/actions/inner@main\" # inner\r\n";

    private const string Nested = """
        name: nested
        on:
          workflow_call:
        jobs:
          shared:
            uses: acme-org/standards/.github/workflows/shared.yml@main

        """;

    private const string Ci = """
        name: ci
        on: pull_request
        jobs:
          test:
            runs-on: ubuntu-slim
            steps:
              - uses: ./actions/inner

        """;

    private const string Passed = """{"check_runs":[{"status":"completed","conclusion":"failure","started_at":"2026-10-14T10:00:00Z"},{"status":"completed","conclusion":"success","started_at":"2026-10-14T11:00:00Z"}]}""";

    private readonly string _format;
    private readonly ReleaseRepository _repository;
    private readonly Recording _processes = new();
    private readonly FakeGitHub _github;
    private string _checkRuns = Passed;
    private bool _releaseExists;

    protected ReleaseCreateTests(string format)
    {
        _format = format;
        _repository = new ReleaseRepository(format, "v0.1.0", ("README.md", "# Test\n"));
        _repository.Write("actions/inner/action.yml", Action);
        _repository.Write("actions/leaf/action.yml", Leaf);
        _repository.Write(".github/workflows/shared.yml", Shared);
        _repository.Write(".github/workflows/nested.yml", Nested);
        _repository.Write(".github/workflows/ci.yml", Ci);
        _repository.Merge("feat: add actions");

        _github = new FakeGitHub(_processes)
            .On(@"^GET repos/acme-org/standards/commits/[0-9a-f]{" + ObjectFormat.Length(format) + @"}/check-runs\?check_name=ci-required&per_page=100$", _ => GhAnswer.Json(_checkRuns))
            .On(@"^release view (\S+) --repo acme-org/standards --json tagName$", call => _releaseExists ? GhAnswer.Text($$"""{"tagName":"{{call[1]}}"}""") : GhAnswer.Failure("release not found"))
            .On(@"^release create .*$", _ =>
            {
                _releaseExists = true;
                return GhAnswer.Text("https://github.com/acme-org/standards/releases/tag/v0.2.0");
            });
    }

    public void Dispose() => _repository.Dispose();

    [Fact]
    public void A_release_commit_on_top_of_the_source_pins_the_self_references_records_the_releases_and_is_tagged_locally()
    {
        var source = _repository.Head;
        var first = _repository.Git("rev-parse", "v0.1.0^{commit}");

        var run = Create("--version", "0.2.0", "--required-check", "ci-required");

        run.AssertSucceeded();
        var commit = run.Outputs["commit"];
        Assert.Equal(("v0.2.0", "0.2.0", source, "v0.1.0"), (run.Outputs["tag"], run.Outputs["version"], run.Outputs["source"], run.Outputs["previous-tag"]));
        Assert.Equal(("true", "false"), (run.Outputs["prerelease"], run.Outputs["published"]));
        Assert.Equal(commit, _repository.Git("rev-parse", "v0.2.0"));
        Assert.Equal(source, _repository.Git("rev-parse", $"{commit}^1"));
        Assert.Equal(run.Outputs["tree"], _repository.Git("rev-parse", $"{commit}^{{tree}}"));
        Assert.Equal(source, _repository.Head);
        Assert.Empty(_repository.Git("status", "--porcelain"));
        Assert.Empty(_repository.Git("worktree", "list", "--porcelain").Split('\n').Where(line => line.StartsWith("worktree ", StringComparison.Ordinal)).Skip(1));
        Assert.Equal(
            [".github/workflows/nested.yml", ".github/workflows/shared.yml", "actions/inner/action.yml", "eng/data/release.json"],
            _repository.Git("diff", "--name-only", source, commit).Split('\n').Order(StringComparer.Ordinal));

        // The record, byte for byte.
        Assert.Equal(
            "{\n" +
            "  \"_comment\": \"Written by standards release create into release v0.2.0 only. check-agent-standards reads it to refuse a pin of acme-org/standards that is not a release's commit.\",\n" +
            "  \"version\": \"0.2.0\",\n" +
            $"  \"source\": \"{source}\",\n" +
            "  \"releases\": [\n" +
            "    {\n" +
            "      \"tag\": \"v0.1.0\",\n" +
            $"      \"commit\": \"{first}\"\n" +
            "    }\n" +
            "  ]\n" +
            "}\n",
            Show(commit, "eng/data/release.json"));

        // Byte for byte: only the ref changes, CRLF and quotes and comments included.
        Assert.Equal(Shared.Replace("inner@main", "inner@v0.2.0", StringComparison.Ordinal), Show(commit, ".github/workflows/shared.yml"));
        Assert.Equal(Action.Replace("leaf@main", "leaf@v0.2.0", StringComparison.Ordinal), Show(commit, "actions/inner/action.yml"));
        Assert.Equal(Nested.Replace("shared.yml@main", "shared.yml@v0.2.0", StringComparison.Ordinal), Show(commit, ".github/workflows/nested.yml"));
        Assert.Equal(Ci, Show(commit, ".github/workflows/ci.yml"));

        var message = _repository.Git("log", "-1", "--format=%B", commit);
        Assert.Equal($"chore(release): v0.2.0\n\nPins this repository's references to its own actions and workflows to v0.2.0.\n\nRelease-Source: {source}", message);
        Assert.Single(_github.Calls, call => call.Line == $"GET repos/acme-org/standards/commits/{source}/check-runs?check_name=ci-required&per_page=100");
        Assert.Contains("Rewrote 3 references in 3 files: `.github/workflows/nested.yml`, `.github/workflows/shared.yml`, `actions/inner/action.yml`. Added `eng/data/release.json`.", run.Summary, StringComparison.Ordinal);
        Assert.Contains($"Callers pin `{commit} # v0.2.0`.", run.Summary, StringComparison.Ordinal);
        Assert.Contains("| Pre-release | True |", run.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_tag_that_exists_is_refused_without_the_tree_an_earlier_run_built()
    {
        Create("--version", "0.2.0").AssertSucceeded();

        Create("--version", "0.2.0").AssertFailed("v0.2.0 already exists, at");
    }

    [Fact]
    public void Publishing_pushes_the_same_tree_and_creates_the_GitHub_release_once_and_a_rerun_is_idempotent()
    {
        var tree = Create("--version", "0.2.0").Outputs["tree"];
        _repository.Git("tag", "-d", "v0.2.0");
        _github.Calls.Clear();

        var run = Create("--version", "v0.2.0", "--expected-tree", tree, "--publish", "--app", App);

        run.AssertSucceeded();
        Assert.Equal(("true", tree), (run.Outputs["published"], run.Outputs["tree"]));
        Assert.Equal($"{run.Outputs["commit"]}\trefs/tags/v0.2.0", _repository.Git("ls-remote", "origin", "refs/tags/v0.2.0"));
        var create = Assert.Single(_github.Calls, call => call.Line.StartsWith("release create", StringComparison.Ordinal));
        Assert.Equal("release create v0.2.0 --repo acme-org/standards --verify-tag --title v0.2.0 --generate-notes --notes-start-tag v0.1.0 --prerelease", create.Line);
        Assert.DoesNotContain(_github.Calls, call => call.Method is not null);
        Assert.Contains("Pushed v0.2.0.", run.Log, StringComparison.Ordinal);
        Assert.Contains("Created the GitHub release v0.2.0.", run.Log, StringComparison.Ordinal);

        _github.Calls.Clear();
        var again = Create("--version", "0.2.0", "--expected-tree", tree, "--publish", "--app", App);
        again.AssertSucceeded();
        Assert.Equal((run.Outputs["commit"], "true"), (again.Outputs["commit"], again.Outputs["published"]));
        Assert.DoesNotContain(_github.Calls, call => call.Line.StartsWith("release create", StringComparison.Ordinal));
        Assert.Contains("v0.2.0 already points at the release commit", again.Log, StringComparison.Ordinal);
        Assert.Contains("The GitHub release v0.2.0 already exists.", again.Log, StringComparison.Ordinal);

        Create("--version", "0.2.0", "--expected-tree", ObjectFormat.Id(_format, '0'), "--publish", "--app", App).AssertFailed("already exists");
    }

    [Fact]
    public void The_release_token_reaches_the_tag_push_alone_through_gits_environment()
    {
        var tree = Create("--version", "0.2.0").Outputs["tree"];
        _repository.Git("tag", "-d", "v0.2.0");
        _processes.Calls.Clear();

        var run = Create(
            [("RELEASE_TOKEN", "the-release-token"), ("GITHUB_SERVER_URL", "https://github.example/")],
            "--version", "0.2.0", "--expected-tree", tree, "--publish", "--app", App);

        run.AssertSucceeded();
        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:the-release-token"));
        Assert.Contains($"::add-mask::{basic}", run.Log, StringComparison.Ordinal);
        var push = Assert.Single(_processes.Calls, call => call.Arguments.Contains("push"));
        Assert.Equal("1", push.Options?.Environment?["GIT_CONFIG_COUNT"]);
        Assert.Equal("http.https://github.example/.extraheader", push.Options?.Environment?["GIT_CONFIG_KEY_0"]);
        Assert.Equal($"AUTHORIZATION: basic {basic}", push.Options?.Environment?["GIT_CONFIG_VALUE_0"]);
        Assert.All(_processes.Calls.Where(call => call != push), call => Assert.False(call.Options?.Environment?.ContainsKey("GIT_CONFIG_COUNT") ?? false));
        Assert.DoesNotContain(_processes.Calls, call => call.Arguments.Any(argument => argument.Contains("the-release-token", StringComparison.Ordinal) || argument.Contains(basic, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("0.2")]
    [InlineData("1.0.0-rc.1")]
    [InlineData("01.0.0")]
    [InlineData("v1.2.3.4")]
    [InlineData("latest")]
    public void A_version_that_is_not_a_release_version_is_refused(string version)
    {
        Create("--version", version).AssertFailed($"'{version}' is not a release version such as 0.2.0.");
    }

    [Fact]
    public void A_version_at_or_below_the_latest_release_is_refused()
    {
        Create("--version", "0.2.0").AssertSucceeded();
        _repository.Merge("fix: next");

        Create("--version", "0.1.5").AssertFailed("v0.1.5 is not above the latest release, v0.2.0.");
    }

    [Theory]
    [InlineData("""{"check_runs":[]}""", "ci-required has not run on")]
    [InlineData("""{"check_runs":[{"status":"in_progress","conclusion":null,"started_at":"2026-10-14T11:00:00Z"}]}""", "ci-required is still in_progress on")]
    [InlineData("""{"check_runs":[{"status":"completed","conclusion":"success","started_at":"2026-10-14T10:00:00Z"},{"status":"completed","conclusion":"failure","started_at":"2026-10-14T11:00:00Z"}]}""", "ci-required concluded 'failure' on")]
    public void A_source_whose_latest_required_check_has_not_passed_is_not_released(string checkRuns, string fragment)
    {
        _checkRuns = checkRuns;

        Create("--version", "0.3.0", "--required-check", "ci-required").AssertFailed(fragment);
        Assert.Empty(_repository.Git("tag", "--list", "v0.3.0"));
    }

    [Fact]
    public void A_source_that_is_not_on_main_is_refused()
    {
        _repository.Git("switch", "--quiet", "-c", "side");
        _repository.Write("side.txt", "side\n");
        _repository.Git("add", "--all");
        _repository.Git("commit", "--quiet", "-m", "side");

        Create("--version", "0.3.0").AssertFailed("is not on origin/main. Releases are cut from main.");
    }

    [Fact]
    public void A_self_reference_that_is_not_at_main_is_refused()
    {
        _repository.Write("actions/inner/action.yml", Action.Replace("leaf@main", "leaf@v0.1.0", StringComparison.Ordinal));
        _repository.Merge("fix: pin by tag");

        Create("--version", "0.3.0").AssertFailed("The source does not follow the self-reference convention:%0Aactions/inner/action.yml:6: 'acme-org/standards/actions/leaf@v0.1.0' must use '@main'.");
    }

    [Fact]
    public void A_source_older_than_the_previous_release_is_refused_and_each_record_lists_every_earlier_release_newest_first()
    {
        var older = _repository.Head;
        _repository.Merge("more");
        Create("--version", "0.2.0").AssertSucceeded();

        Create("--version", "0.3.0", "--source", older).AssertFailed("does not contain v0.2.0's source");

        _repository.Merge("fix: next");
        var third = Create("--version", "0.3.0");
        third.AssertSucceeded();
        var record = JsonNode.Parse(Show(third.Outputs["commit"], "eng/data/release.json"))!;
        Assert.Equal(["v0.2.0", "v0.1.0"], record["releases"]!.AsArray().Select(release => (string?)release!["tag"]));
        Assert.Equal(_repository.Git("rev-parse", "v0.2.0^{commit}"), (string?)record["releases"]![0]!["commit"]);
    }

    [Fact]
    public void A_source_that_carries_a_release_record_is_refused()
    {
        _repository.Write("eng/data/release.json", "{}\n");
        _repository.Merge("fix: a stray record");

        Create("--version", "0.4.0").AssertFailed("The source has eng/data/release.json, which only a release commit carries. Remove it from main.");
    }

    [Fact]
    public void A_tree_that_is_not_a_full_ID_is_refused()
    {
        Create("--version", "0.2.0", "--expected-tree", "not-a-tree").AssertFailed("'not-a-tree' is not a full tree ID, of 40 or 64 characters.");
        Create("--version", "0.2.0", "--expected-tree", new string('a', 50)).AssertFailed("is not a full tree ID");
    }

    [Theory]
    [InlineData("")]
    [InlineData("another-app")]
    public void Only_the_App_the_settings_name_publishes(string app)
    {
        var tree = Create("--version", "0.2.0").Outputs["tree"];
        _repository.Git("tag", "-d", "v0.2.0");
        _github.Calls.Clear();

        Create("--version", "0.2.0", "--expected-tree", tree, "--publish", "--app", app).AssertFailed($"--app is '{app}', but standards.json's release App is '{App}'.");

        Assert.Empty(_repository.Git("ls-remote", "origin", "refs/tags/v0.2.0"));
        Assert.Empty(_github.Calls);
    }

    private ReleaseRun Create(params string[] options) => Create([], options);

    private ReleaseRun Create((string Name, string Value)[] variables, params string[] options)
    {
        using var job = new FakeJob();
        foreach (var (name, value) in variables)
        {
            job.Variables[name] = value;
        }

        var exitCode = job.Run(_github, ["release", "create", "--repo-root", _repository.Path, .. options]);
        return new ReleaseRun(exitCode, job.Outputs.ToDictionary(), job.Log.ToString(), job.Errors.ToString(), job.Summary);
    }

    private string Show(string commit, string path)
    {
        var result = IsolatedProcessRunner.Instance.Run("git", ["-C", _repository.Path, "cat-file", "blob", $"{commit}:{path}"]);
        Assert.True(result.Succeeded, result.Text);
        return result.StandardOutput;
    }
}

public sealed class ReleaseCreateSha1Tests() : ReleaseCreateTests(ObjectFormat.Sha1);

public sealed class ReleaseCreateSha256Tests() : ReleaseCreateTests(ObjectFormat.Sha256);

/// <summary>What one run of a release command left.</summary>
internal sealed record ReleaseRun(int ExitCode, IReadOnlyDictionary<string, string> Outputs, string Log, string Errors, string Summary)
{
    public void AssertSucceeded() => Assert.True(ExitCode == 0, $"{Log}\n{Errors}");

    public void AssertFailed(string fragment)
    {
        Assert.Equal(1, ExitCode);
        Assert.Contains("::error title=standards release failed::", Log, StringComparison.Ordinal);
        Assert.Contains(fragment, Log, StringComparison.Ordinal);
        Assert.Empty(Errors);
    }
}

/// <summary>Runs every call through the isolated runner, recording each.</summary>
internal sealed class Recording : IProcessRunner
{
    public List<(IReadOnlyList<string> Arguments, ProcessOptions? Options)> Calls { get; } = [];

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, ProcessOptions? options = null)
    {
        Calls.Add((arguments, options));
        return IsolatedProcessRunner.Instance.Run(fileName, arguments, options);
    }
}
