using System.Text.Json.Nodes;

namespace Standards.Tests.Tiers;

/// <summary>
/// <c>check-pins</c>, the first step of check-agent-standards. A release record and
/// caller checkouts are written to a temporary folder. The check passes a pin to the release it runs
/// from or an earlier one, labelled with its tag, and fails a pin to any other commit, a branch or
/// tag ref, a later release, and a wrong or missing label. Run from a checkout rather than a
/// release, it checks nothing.
/// </summary>
public abstract class ReleasePinCheckTests : IDisposable
{
    private readonly string _v18;
    private readonly string _v19;
    private readonly string _v20; // the release the check runs from
    private readonly string _v21; // a later release it cannot know
    private readonly string _branch;
    private static readonly string[] Preamble = ["jobs:", "  build:", "    runs-on: ubuntu-slim", "    steps:"];
    private readonly StandardsWork _work = new();
    private readonly string _manifest;

    protected ReleasePinCheckTests(string format)
    {
        _v18 = ObjectFormat.Id(format, 'a');
        _v19 = ObjectFormat.Id(format, 'b');
        _v20 = ObjectFormat.Id(format, 'c');
        _v21 = ObjectFormat.Id(format, 'd');
        _branch = ObjectFormat.Id(format, 'e');
        _manifest = _work["release.json"];
        File.WriteAllText(_manifest, new JsonObject
        {
            ["version"] = "0.20.0",
            ["source"] = ObjectFormat.Id(format, 'f'),
            ["releases"] = new JsonArray(new JsonObject { ["tag"] = "v0.19.0", ["commit"] = _v19 }, new JsonObject { ["tag"] = "v0.18.0", ["commit"] = _v18 }),
        }.ToJsonString());
    }

    public void Dispose() => _work.Dispose();

    private CheckRun Check(string[] lines, string? actionRef = null, string? actionPath = null, string? manifest = null)
    {
        var target = _work[Guid.NewGuid().ToString("N")];
        StandardsWork.Write(Path.Combine(target, ".github/workflows/ci.yml"), string.Join("\r\n", Preamble.Concat(lines.Select(line => $"      - uses: {line}"))) + "\r\n");
        using var job = new FakeJob();
        var exit = job.Run(
            IsolatedProcessRunner.Instance,
            "check-pins", "--target-root", target, "--action-ref", actionRef ?? _v20, "--action-path", actionPath ?? _work.Root, "--manifest", manifest ?? _manifest);
        return new CheckRun(exit == 0, job.Log.ToString().ReplaceLineEndings("\n"));
    }

    private sealed record CheckRun(bool Passed, string Text);

    [Fact]
    public void Pins_to_the_release_the_check_runs_from_pass_and_only_source_pins_count()
    {
        var run = Check([$"acme-org/standards/actions/setup-dotnet@{_v20} # v0.20.0", $"acme-org/standards/.github/workflows/dotnet-ci.yml@{_v20} # v0.20.0", $"actions/checkout@{_branch} # v7.0.1", "./actions/local"]);

        Assert.True(run.Passed, run.Text);
        Assert.Equal("Every acme-org/standards pin (2) is a release's commit, labelled with its tag, up to v0.20.0.\n", run.Text);
    }

    /// <summary>What <c>actions/check-pins</c> runs: another repository's settings, and the folder of the action that called it.</summary>
    [Fact]
    public void Another_repositorys_pins_are_checked_with_its_own_settings_and_the_calling_actions_folder()
    {
        var release = _work[$"_actions/acme-org/hub/{_v20}"];
        StandardsWork.Write(Path.Combine(release, "eng/data/release.json"), File.ReadAllText(_manifest));
        var settings = Path.Combine(release, "hub.json");
        StandardsWork.Write(settings, File.ReadAllText(RepositoryFiles.Settings).Replace("\"acme-org/standards\"", "\"acme-org/hub\"", StringComparison.Ordinal));
        var target = _work["caller"];

        string Run(int expected, string label)
        {
            StandardsWork.Write(
                Path.Combine(target, ".github/workflows/ci.yml"),
                $"      - uses: acme-org/hub/actions/check-pins@{_v20} # {label}\n      - uses: acme-org/standards/actions/check-agent-standards@{_branch} # v9.9.9\n");
            using var job = new FakeJob();
            Assert.Equal(expected, job.Run(IsolatedProcessRunner.Instance, "check-pins", "--settings", settings, "--target-root", target, "--action-path", Path.Combine(release, "actions/check-pins")));
            return job.Log.ToString();
        }

        Assert.Contains("Every acme-org/hub pin (1) is a release's commit", Run(0, "v0.20.0"), StringComparison.Ordinal);
        Assert.Contains("but labelled # v0.19.0. Label it # v0.20.0.", Run(1, "v0.19.0"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_action_path_fails_rather_than_check_nothing()
    {
        using var job = new FakeJob();

        Assert.Equal(1, job.Run(IsolatedProcessRunner.Instance, "check-pins", "--target-root", _work.Root, "--action-path", string.Empty));
        Assert.Contains("--action-path is empty. Give it github.action_path.", job.Log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Pins_to_earlier_releases_pass()
    {
        var run = Check([$"acme-org/standards/actions/setup-dotnet@{_v19} # v0.19.0", $"acme-org/standards/actions/x@{_v18}   #   v0.18.0"]);

        Assert.True(run.Passed, run.Text);
    }

    [Fact]
    public void A_pin_to_a_commit_that_is_no_release_fails_and_says_why()
    {
        var run = Check([$"acme-org/standards/actions/setup-dotnet@{_branch} # v0.20.0"]);

        Assert.False(run.Passed);
        Assert.Contains($"::error::.github/workflows/ci.yml:5: acme-org/standards is pinned at {_branch} (# v0.20.0), which is not v0.20.0, the release this check runs from, or any release before it. Pin a release: a commit on a pull request's branch or on main was never released.\n", run.Text, StringComparison.Ordinal);
        Assert.Contains("::error title=standards check-pins failed::1 of 1 acme-org/standards pins name no release, or not the release they pin.", run.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pin_to_a_main_commit_labelled_main_fails()
    {
        var run = Check([$"acme-org/standards/actions/setup-dotnet@{_branch} # main"]);

        Assert.False(run.Passed);
        Assert.Contains("(no # vX.Y.Z label)", run.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pin_to_a_later_release_than_the_check_fails()
    {
        var run = Check([$"acme-org/standards/actions/setup-dotnet@{_v21} # v0.21.0", $"acme-org/standards/actions/x@{_v20} # v0.20.0"]);

        Assert.False(run.Passed);
        Assert.Contains("1 of 2", run.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("v0.20.0")]
    [InlineData("claude/branch")]
    public void A_pin_to_a_ref_that_is_not_a_commit_fails(string reference)
    {
        var run = Check([$"acme-org/standards/actions/setup-dotnet@{reference}"]);

        Assert.False(run.Passed);
        Assert.Contains($"::error::.github/workflows/ci.yml:5: acme-org/standards is used at @{reference}. Pin a release's full commit ID, of 40 or 64 characters, with its tag in a comment.", run.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_commit_cut_short_or_run_on_is_not_a_full_ID()
    {
        foreach (var reference in new[] { _v20[..^1], _v20 + "c", _v20.ToUpperInvariant() })
        {
            var run = Check([$"acme-org/standards/actions/setup-dotnet@{reference} # v0.20.0"]);

            Assert.False(run.Passed);
            Assert.Contains($"acme-org/standards is used at @{reference}.", run.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_releases_commit_labelled_with_another_release_or_none_fails()
    {
        var mislabelled = Check([$"acme-org/standards/actions/setup-dotnet@{_v19} # v0.20.0"]);
        var unlabelled = Check([$"acme-org/standards/actions/setup-dotnet@{_v19}"]);

        Assert.False(mislabelled.Passed);
        Assert.Contains("is pinned at v0.19.0's commit, but labelled # v0.20.0. Label it # v0.19.0.", mislabelled.Text, StringComparison.Ordinal);
        Assert.False(unlabelled.Passed);
        Assert.Contains("but labelled no # vX.Y.Z label. Label it # v0.19.0.", unlabelled.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_repository_name_matches_in_any_case_and_another_repository_is_not_checked()
    {
        Assert.False(Check([$"Acme-Org/Standards/actions/setup-dotnet@{_branch} # v0.20.0"]).Passed);
        Assert.True(Check([$"acme-org/standards-other/actions/a@{_branch} # v1.0.0"]).Passed);
    }

    [Fact]
    public void The_checks_own_commit_comes_from_its_download_path_when_the_ref_is_not_a_commit()
    {
        var path = _work[$"_actions/acme-org/standards/{_v20}/actions/check-agent-standards"];

        var run = Check([$"acme-org/standards/actions/setup-dotnet@{_v20} # v0.20.0"], actionRef: string.Empty, actionPath: path);

        Assert.True(run.Passed, run.Text);
    }

    [Fact]
    public void Run_at_a_tag_a_pin_labelled_with_its_own_release_only_warns()
    {
        var own = Check([$"acme-org/standards/actions/setup-dotnet@{_branch} # v0.20.0"], actionRef: "v0.20.0");
        var earlier = Check([$"acme-org/standards/actions/setup-dotnet@{_branch} # v0.19.0"], actionRef: "v0.20.0");

        Assert.True(own.Passed, own.Text);
        Assert.Contains($"::warning file=.github/workflows/ci.yml,line=5::acme-org/standards is pinned at {_branch[..12]} # v0.20.0, this check's own release, whose commit it cannot confirm: it was not run at a commit ID.", own.Text, StringComparison.Ordinal);
        Assert.False(earlier.Passed);
    }

    [Fact]
    public void Without_a_release_record_from_a_checkout_nothing_is_checked()
    {
        var run = Check([$"acme-org/standards/actions/setup-dotnet@{_branch} # v0.20.0"], manifest: _work["missing.json"]);

        Assert.True(run.Passed);
        Assert.Equal("This check runs from a checkout of acme-org/standards, not one of its releases, so it checks no pins.\n", run.Text);
    }

    [Fact]
    public void The_release_record_is_found_beside_the_action_by_default()
    {
        var actionPath = _work["release/actions/check-agent-standards"];
        Directory.CreateDirectory(actionPath);
        Directory.CreateDirectory(_work["release/eng/data"]);
        File.Copy(_manifest, _work["release/eng/data/release.json"]);
        var target = _work["defaults"];
        StandardsWork.Write(Path.Combine(target, ".github/workflows/ci.yml"), $"jobs:\n  a:\n    steps:\n      - uses: acme-org/standards/actions/x@{_branch} # v0.20.0\n");
        using var job = new FakeJob();
        job.Variables["GITHUB_ACTION_PATH"] = actionPath;

        var exit = job.Run(IsolatedProcessRunner.Instance, "check-pins", "--target-root", target, "--action-ref", _v20);

        Assert.Equal(1, exit);
        Assert.Contains("1 of 1 acme-org/standards pins name no release", job.Log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_release_record_with_no_version_is_refused()
    {
        File.WriteAllText(_manifest, "{\"version\":\"main\"}");

        var run = Check([$"acme-org/standards/actions/setup-dotnet@{_v20} # v0.20.0"]);

        Assert.False(run.Passed);
        Assert.Contains($"{_manifest} names no release version.", run.Text, StringComparison.Ordinal);
    }
}

public sealed class ReleasePinCheckSha1Tests() : ReleasePinCheckTests(ObjectFormat.Sha1);

public sealed class ReleasePinCheckSha256Tests() : ReleasePinCheckTests(ObjectFormat.Sha256);
