using System.Text.Json.Nodes;

namespace Standards.Tests.OwnRelease;

/// <summary>
/// <c>release next</c> releases nothing when nothing has merged since the last release, and
/// otherwise the newest main commit whose ci-required passed, at the version the titles since the
/// last release call for. git runs against a temporary repository and a bare origin; gh answers the
/// check-runs API per commit, with an older failed attempt first so that only the latest run counts.
/// </summary>
public abstract class NextReleaseTests
{
    private readonly string _format;
    private readonly Dictionary<string, string> _checks = [];
    private readonly FakeGitHub _github;

    protected NextReleaseTests(string format)
    {
        _format = format;
        _github = new FakeGitHub(IsolatedProcessRunner.Instance)
            .On(@"^GET repos/acme-org/standards/commits/([0-9a-f]+)/check-runs\?check_name=ci-required&per_page=100$", call =>
            {
                Assert.Equal(ObjectFormat.Length(format), call[1].Length);
                if (!_checks.TryGetValue(call[1], out var state))
                {
                    return GhAnswer.Json("""{"check_runs":[]}""");
                }

                var older = new JsonObject { ["status"] = "completed", ["conclusion"] = "failure", ["started_at"] = "2026-11-14T04:00:00Z" };
                var latest = state == "in_progress"
                    ? new JsonObject { ["status"] = "in_progress", ["conclusion"] = null, ["started_at"] = "2026-11-14T05:00:00Z" }
                    : new JsonObject { ["status"] = "completed", ["conclusion"] = state, ["started_at"] = "2026-11-14T05:00:00Z" };
                return GhAnswer.Json(new JsonObject { ["check_runs"] = new JsonArray(older, latest) }.ToJsonString());
            });
    }

    [Fact]
    public void Nothing_since_the_last_release_commit_releases_nothing_and_reads_no_check()
    {
        using var repository = new ReleaseRepository(_format);
        repository.Merge("feat: one");
        repository.Release("v0.2.0");

        var run = Next(repository);

        run.AssertSucceeded();
        Assert.Equal(("false", "v0.2.0"), (run.Outputs["release"], run.Outputs["previous-tag"]));
        Assert.Equal("nothing has merged to main since v0.2.0", run.Outputs["reason"]);
        Assert.Empty(_github.Calls);
        Assert.Contains("## No release", run.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void The_newest_green_commit_is_released_at_the_version_its_titles_call_for_and_newer_ones_wait()
    {
        using var repository = new ReleaseRepository(_format);
        repository.Merge("feat: one");
        repository.Release("v0.2.0");

        var fix = repository.Merge("fix(sql): one");
        _checks[fix] = "success";
        var run = Next(repository);
        Assert.Equal(("true", "0.2.1", "patch", fix), (run.Outputs["release"], run.Outputs["version"], run.Outputs["bump"], run.Outputs["source"]));
        Assert.Contains("- fix(sql): one", run.Summary, StringComparison.Ordinal);

        var feature = repository.Merge("feat(release): two");
        _checks[feature] = "in_progress";
        run = Next(repository);
        Assert.Equal((fix, "0.2.1"), (run.Outputs["source"], run.Outputs["version"]));
        Assert.EndsWith($"newer commits wait: {feature[..12]} (ci-required in_progress)", run.Outputs["reason"], StringComparison.Ordinal);
        Assert.Contains($"Waiting for a later release: {feature[..12]} (ci-required in_progress).", run.Summary, StringComparison.Ordinal);

        _checks[feature] = "success";
        run = Next(repository);
        Assert.Equal((feature, "0.3.0"), (run.Outputs["source"], run.Outputs["version"]));
        Assert.Equal("2 commit(s) since v0.2.0, the newest to pass ci-required", run.Outputs["reason"]);

        _checks[fix] = "failure";
        _checks[feature] = "failure";
        run = Next(repository);
        run.AssertSucceeded();
        Assert.Equal("false", run.Outputs["release"]);
        Assert.StartsWith("no commit on main since v0.2.0 has passed ci-required yet: ", run.Outputs["reason"], StringComparison.Ordinal);
        Assert.Contains("(ci-required failure)", run.Outputs["reason"], StringComparison.Ordinal);
        Assert.Contains("::warning title=No release::no commit on main since v0.2.0 has passed ci-required yet: ", run.Log, StringComparison.Ordinal);

        _checks.Clear();
        Assert.Contains("(ci-required missing)", Next(repository).Outputs["reason"], StringComparison.Ordinal);

        run = Next(repository, requiredCheck: null);
        Assert.Equal((feature, "2 commit(s) since v0.2.0, the newest on main"), (run.Outputs["source"], run.Outputs["reason"]));
    }

    [Theory]
    [InlineData("feat(sql)!: read the ledger elsewhere", "", "0.2.0", "minor")]
    [InlineData("refactor: tidy", "BREAKING CHANGE: inputs renamed", "0.2.0", "minor")]
    [InlineData("featured: not a type", "", "0.1.1", "patch")]
    public void While_the_major_is_0_a_break_or_a_feature_is_a_minor_release(string subject, string body, string version, string bump)
    {
        using var repository = new ReleaseRepository(_format);
        var commit = repository.Merge(subject, body);
        _checks[commit] = "success";

        var run = Next(repository);

        Assert.Equal((version, bump), (run.Outputs["version"], run.Outputs["bump"]));
    }

    [Fact]
    public void From_1_0_0_versions_are_semantic_in_full_when_the_previous_release_is_a_main_commit()
    {
        using var repository = new ReleaseRepository(_format, "v1.4.2");
        _checks[repository.Merge("docs: a note")] = "success";
        Assert.Equal("1.4.3", Next(repository).Outputs["version"]);
        _checks[repository.Merge("feat(agents): a skill")] = "success";
        Assert.Equal("1.5.0", Next(repository).Outputs["version"]);
        _checks[repository.Merge("fix!: drop an input")] = "success";
        var run = Next(repository);
        Assert.Equal(("2.0.0", "major"), (run.Outputs["version"], run.Outputs["bump"]));
    }

    [Fact]
    public void A_repository_without_a_release_or_a_fetched_branch_is_refused()
    {
        using var repository = new ReleaseRepository(_format);
        repository.Git("tag", "-d", "v0.1.0");
        Next(repository).AssertFailed("There is no vX.Y.Z release to follow. Release the first version by hand.");

        Next(repository, branch: "trunk").AssertFailed("origin/trunk is not fetched. Check out with full history.");
    }

    private ReleaseRun Next(ReleaseRepository repository, string? requiredCheck = "ci-required", string branch = "main")
    {
        using var job = new FakeJob();
        List<string> arguments = ["release", "next", "--repo-root", repository.Path, "--branch", branch];
        if (requiredCheck is not null)
        {
            arguments.AddRange(["--required-check", requiredCheck]);
        }

        var exitCode = job.Run(_github, [.. arguments]);
        return new ReleaseRun(exitCode, job.Outputs.ToDictionary(), job.Log.ToString(), job.Errors.ToString(), job.Summary);
    }
}

public sealed class NextReleaseSha1Tests() : NextReleaseTests(ObjectFormat.Sha1);

public sealed class NextReleaseSha256Tests() : NextReleaseTests(ObjectFormat.Sha256);
