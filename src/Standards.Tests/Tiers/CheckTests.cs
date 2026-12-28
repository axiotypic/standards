using System.Runtime.Versioning;
using Standards.Tiers;
using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// <c>check</c>, the second step of check-agent-standards, on a repository that
/// holds the shared tier: it ignores line endings and local sections, fails an edited copy or block
/// and says where to change it, and passes again once the sync repairs it.
/// </summary>
public sealed class CheckTests : IDisposable
{
    private readonly StandardsWork _work = new();
    private readonly string _target;

    public CheckTests()
    {
        _target = _work.NewTarget("target");
        SetWorkflowsPin(_target, "v1.2.3");
        Synced(Shared, _target, "v1.2.3", insertBlock: true);
    }

    public void Dispose() => _work.Dispose();

    private string AgentsPath => Path.Combine(_target, "AGENTS.md");

    private string Conventions => Path.Combine(_target, "docs/agents/conventions.md");

    [Fact]
    public void A_fresh_copy_passes_and_says_what_it_checked()
    {
        var run = Check(_target);

        Assert.True(run.Passed, run.Text);
        var files = SharedTier is var tier ? (2 * tier.Skills.Count) + tier.Guides.Count : 0;
        Assert.Equal($"PASS: acme-org/standards agents:shared v1.2.3: the block and {files} files match, and so does the pin, acme-org/standards v1.2.3, on .github/workflows/ci.yml:4.\n", run.Text);
    }

    [Fact]
    public void Line_endings_and_local_sections_do_not_count()
    {
        File.WriteAllText(Conventions, Read(Conventions).Replace("\n", "\r\n", StringComparison.Ordinal));
        File.AppendAllText(AgentsPath, "\nMore repository rules.\n");

        AssertPasses(_target);
    }

    [Fact]
    public void An_edited_guide_or_skill_fails_and_says_where_to_add_to_it()
    {
        File.AppendAllText(Conventions, "Local edit.\r\n");
        AssertFails(_target, @"docs/agents/conventions\.md, from acme-org/standards agents:shared, has been edited\. .*docs/agents/guides/conventions\.md");

        var skill = SharedTier.Skills[0].Name;
        File.AppendAllText(Path.Combine(_target, $".claude/skills/{skill}/SKILL.md"), "Local edit.\n");
        AssertFails(_target, $@"docs/agents/skills/{skill}\.md");

        Synced(Shared, _target, "v1.2.3");
        AssertPasses(_target);
    }

    [Fact]
    public void An_edited_or_remarked_block_fails_and_a_sync_repairs_it()
    {
        var agents = Read(AgentsPath);

        File.WriteAllText(AgentsPath, agents.Replace("## Shared conventions", "## Shared conventions, edited", StringComparison.Ordinal));
        AssertFails(_target, @"agents:shared block in AGENTS\.md has been edited");

        File.WriteAllText(AgentsPath, agents.Replace("agents:shared v1.2.3 -->", "agents:shared v1.2.4 -->", StringComparison.Ordinal));
        AssertFails(_target, @"marked v1\.2\.4, but synced\.json records v1\.2\.3");

        File.WriteAllText(AgentsPath, agents.Replace("<!-- END acme-org/standards agents:shared -->", string.Empty, StringComparison.Ordinal));
        AssertFails(_target, "no '<!-- END acme-org/standards agents:shared -->'");
        AssertRefused(Sync(Shared, _target, "v1.2.3"), "no '<!-- END");

        File.WriteAllText(AgentsPath, agents.Replace("## Shared conventions", "## Shared conventions, edited", StringComparison.Ordinal));
        Synced(Shared, _target, "v1.2.3");
        AssertPasses(_target);
    }

    [Fact]
    public void A_missing_copy_or_AGENTS_md_fails()
    {
        File.Delete(Conventions);
        AssertFails(_target, @"docs/agents/conventions\.md, from acme-org/standards agents:shared, is missing\.");

        File.Delete(AgentsPath);
        AssertFails(_target, @"FAIL: AGENTS\.md is missing\.");
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public void A_file_that_cannot_be_read_is_a_failure_and_the_check_goes_on()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "File modes are Unix's.");
        Write(Path.Combine(_target, ".editorconfig"), "root = true\n");
        File.SetUnixFileMode(Path.Combine(_target, ".editorconfig"), UnixFileMode.None);
        File.SetUnixFileMode(AgentsPath, UnixFileMode.None);
        try
        {
            var run = Check(_target);

            Assert.False(run.Passed);
            var lines = run.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.StartsWith("PASS: acme-org/standards agents:shared v1.2.3: ", lines[0], StringComparison.Ordinal);
            Assert.Matches(@"^FAIL: .*AGENTS\.md", lines[1]);
            Assert.Matches(@"^FAIL: .*\.editorconfig", lines[2]);
            Assert.StartsWith("2 agent standards checks failed: ", lines[3], StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(Path.Combine(_target, ".editorconfig"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(AgentsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Theory]
    [InlineData("files", "../old-guide.md")]
    [InlineData("blocks", ".git/config")]
    [InlineData("files", "AGENTS.md")]
    public void Invalid_recorded_paths_fail_before_sync_changes_any_copies(string map, string path)
    {
        var state = State(_target);
        var tier = state["tiers"]![0]!.AsObject();
        tier[map] = new System.Text.Json.Nodes.JsonObject { [path] = "unused" };
        Write(Path.Combine(_target, AgentText.StatePath), state.ToJsonString());
        var before = TreeHash(_target);

        Assert.False(Check(_target).Passed);
        Assert.False(Sync(Shared, _target, "v1.2.4").Passed);
        Assert.Equal(before, TreeHash(_target));
    }

    [Fact]
    public void Sync_rejects_a_link_in_a_destination_directory()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links requires privileges on Windows.");
        var fresh = _work.NewTarget("linked");
        Directory.CreateSymbolicLink(Path.Combine(fresh, "docs"), Path.Combine(_target, "docs"));
        try
        {
            AssertRefused(Sync(Shared, fresh, "v1.2.4", insertBlock: true), "follows a link");
            Assert.Empty(Blocks(fresh));
        }
        finally
        {
            Directory.Delete(Path.Combine(fresh, "docs"));
        }
    }

    [Fact]
    public void An_explicit_skill_uses_its_manifest_spelling()
    {
        var fresh = _work.NewTarget("explicit");
        var skill = SharedTier.Skills[0].Name;
        Synced(Shared, fresh, "v1.2.3", true, skill.ToUpperInvariant());

        Assert.Contains(State(fresh)["tiers"]![0]!["files"]!.AsObject(), pair => pair.Key == $".agents/skills/{skill}/SKILL.md");
    }

    [Fact]
    public void A_repository_that_adopted_nothing_fails()
    {
        var run = Check(_work.NewTarget("unadopted"));

        Assert.False(run.Passed);
        Assert.Contains("docs/agents/synced.json is missing, so this repository has not adopted the agent standards.", run.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failure_is_one_error_annotation_after_the_lines_it_found()
    {
        File.AppendAllText(Conventions, "Local edit.\n");
        using var job = new FakeJob();

        var exit = job.Run(IsolatedProcessRunner.Instance, "check", "--target-root", _target);

        Assert.Equal(1, exit);
        var lines = job.Log.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("FAIL: docs/agents/conventions.md, from acme-org/standards agents:shared, has been edited.", lines[0], StringComparison.Ordinal);
        Assert.Equal(
            "::error title=standards check failed::1 agent standards checks failed: the copies differ from docs/agents/synced.json or from this repository's pins. Change the standards at their source, and copy a tier again with its sync.",
            lines[^1]);
        Assert.Empty(job.Errors.ToString());
    }
}
