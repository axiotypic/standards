using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Standards.Tiers;
using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// <c>sync</c> with the shared tier alone: it adopts a repository, writes the
/// block, guides and skills, leaves the repository's own files alone, is idempotent, and removes
/// what it stops copying.
/// </summary>
public sealed class SyncTests : IDisposable
{
    private readonly StandardsWork _work = new();

    public void Dispose() => _work.Dispose();

    private static List<string> SharedSkills => SharedTier.Skills.Select(skill => skill.Name).ToList();

    private static List<string> SharedGuides => TierManifest.Read(Shared).Guides.Select(guide => Path.GetFileName(guide.Source)).ToList();

    [Fact]
    public void A_repository_without_markers_is_refused_unless_it_is_adopting()
    {
        var target = _work.NewTarget("refused");

        AssertRefused(Sync(Shared, target, "v1.2.3"), "--insert-block");
        AssertRefused(Sync(Shared, target, "2026.183.4", insertBlock: true), "release");
        AssertRefused(Sync(Service, target, "v1.2.3", insertBlock: true), "Acme.Core.AgentStandards");
        AssertRefused(Sync(_work.Root, target, "v1.2.3"), "tier.json");
        var tight = _work.CopyTier(Shared, "tight", manifest => manifest["block"]!["maxBytes"] = 100);
        AssertRefused(Sync(tight, target, "v1.2.3", insertBlock: true), "over its limit");
    }

    [Fact]
    public void Adoption_inserts_the_block_after_the_heading_and_copies_everything()
    {
        var target = _work.NewTarget("target", "# Agent instructions\r\n\r\nRepository rules.\r\n");
        SetWorkflowsPin(target, "v1.2.3");
        Write(Path.Combine(target, ".agents/skills/local-skill/SKILL.md"), "---\nname: local-skill\ndescription: Local.\n---\n");
        Write(Path.Combine(target, "docs/agents/issue-tracker.md"), "# Local guide\n");

        Synced(Shared, target, "v1.2.3", insertBlock: true);

        var agents = Read(Path.Combine(target, "AGENTS.md"));
        Assert.Matches(@"\A# Agent instructions\n\n<!-- BEGIN acme-org/standards agents:shared v1\.2\.3 -->\n## ", agents);
        Assert.Matches(@"<!-- END acme-org/standards agents:shared -->\n\nRepository rules\.", agents);
        foreach (var skill in SharedSkills)
        {
            foreach (var folder in new[] { ".agents/skills", ".claude/skills" })
            {
                var copied = Read(Path.Combine(target, $"{folder}/{skill}/SKILL.md"));
                Assert.StartsWith($"---\nname: {skill}\n", copied, StringComparison.Ordinal);
                Assert.Contains($"\n---\n\n<!-- Copied from acme-org/standards standards/shared/skills/{skill["acme-".Length..]}/SKILL.md at v1.2.3. Change it there; the check-agent-standards action fails on local edits. -->\n", copied, StringComparison.Ordinal);
            }
        }

        foreach (var guide in SharedGuides)
        {
            Assert.Matches(
                $@"\A<!-- Copied from acme-org/standards standards/shared/docs/{System.Text.RegularExpressions.Regex.Escape(guide)} at v1\.2\.3\. [^\n]* If docs/agents/guides/{System.Text.RegularExpressions.Regex.Escape(guide)} exists, read it too: [^\n]*-->\n\n# ",
                Read(Path.Combine(target, $"docs/agents/{guide}")));
        }

        Assert.Equal("# Local guide\n", Read(Path.Combine(target, "docs/agents/issue-tracker.md")));
        Assert.True(File.Exists(Path.Combine(target, ".agents/skills/local-skill/SKILL.md")));

        var state = State(target);
        Assert.Equal("agent-standards/2", (string?)state["format"]);
        var record = Assert.Single(state["tiers"]!.AsArray())!.AsObject();
        Assert.Equal(("acme-org/standards", "shared", "v1.2.3", "workflows"), ((string?)record["source"], (string?)record["tier"], (string?)record["version"], (string?)record["pin"]!["kind"]));
        Assert.Equal((2 * SharedSkills.Count) + SharedGuides.Count, record["files"]!.AsObject().Count);
        Assert.Empty(LinkFailures(target));
        AssertPasses(target);

        // A second sync at the same version changes nothing.
        var before = TreeHash(target);
        Synced(Shared, target, "v1.2.3");
        Assert.Equal(before, TreeHash(target));
    }

    [Fact]
    public void A_skill_is_copied_under_its_prefix_and_every_mention_of_it_follows()
    {
        var target = Adopted("prefixed");

        var skill = Read(Path.Combine(target, ".claude/skills/acme-create-pr/SKILL.md"));
        Assert.Contains("1. Review the change with [acme-code-review](../acme-code-review/SKILL.md).\n", skill, StringComparison.Ordinal);
        Assert.Contains("steps in `docs/agents/skills/acme-create-pr.md`.\n", skill, StringComparison.Ordinal);
        Assert.Contains("[acme-create-pr](../../.agents/skills/acme-create-pr/SKILL.md)", Read(Path.Combine(target, "docs/agents/conventions.md")), StringComparison.Ordinal);
        Assert.Contains("(.agents/skills/acme-create-pr/SKILL.md)", Read(Path.Combine(target, "AGENTS.md")), StringComparison.Ordinal);
        // The same words that do not name the skill are left alone.
        Assert.Contains("A code-review is not always this skill.", Read(Path.Combine(target, ".claude/skills/acme-code-review/SKILL.md")), StringComparison.Ordinal);
        Assert.Empty(LinkFailures(target));
        AssertPasses(target);
    }

    [Fact]
    public void Another_prefix_renames_the_copies_and_none_keeps_the_names()
    {
        var target = Adopted("renamed");
        var options = Path.Combine(target, AgentText.OptionsPath);

        Write(options, "{ \"skillPrefix\": \"other-\" }");
        Synced(Shared, target, "v1.2.3");
        Assert.Equal(["other-code-review", "other-create-issue", "other-create-pr"], Skills(target));
        AssertPasses(target);

        Write(options, "{ \"skillPrefix\": \"\" }");
        Synced(Shared, target, "v1.2.3");
        Assert.Equal(["code-review", "create-issue", "create-pr"], Skills(target));
        Assert.Contains("[code-review](../code-review/SKILL.md)", Read(Path.Combine(target, ".claude/skills/create-pr/SKILL.md")), StringComparison.Ordinal);
        AssertPasses(target);
    }

    [Theory]
    [InlineData(null, "has no skillPrefix, which goes before the name of each skill acme-org/standards agents:shared copies")]
    [InlineData("{ \"tiers\": {} }", "has no skillPrefix")]
    [InlineData("{ \"skillPrefix\": \"acme\" }", "'acme' is not lowercase letters, digits and hyphens that end in a hyphen")]
    [InlineData("{ \"skillPrefix\": \"../acme-\" }", "'../acme-' is not lowercase letters, digits and hyphens that end in a hyphen")]
    public void A_repository_that_chooses_no_prefix_or_a_bad_one_is_refused_and_nothing_is_written(string? options, string message)
    {
        var target = Adopted("no-prefix");
        var path = Path.Combine(target, AgentText.OptionsPath);
        if (options is null)
        {
            File.Delete(path);
        }
        else
        {
            Write(path, options);
        }

        var before = TreeHash(target);

        AssertRefused(Sync(Shared, target, "v1.2.4"), Regex.Escape(message));

        Assert.Equal(before, TreeHash(target));
    }

    [Fact]
    public void A_tier_that_copies_no_skill_or_names_its_own_needs_no_prefix()
    {
        var target = _work.NewTarget("unprefixed");
        File.Delete(Path.Combine(target, AgentText.OptionsPath));
        var none = _work.CopyTier(Shared, "no-skills", manifest =>
        {
            manifest["tier"] = "no-skills";
            manifest["skills"] = new JsonArray();
            manifest["guides"] = new JsonObject();
        });
        // Its block links to a skill it does not copy.
        Write(Path.Combine(none, "instructions/AGENTS.block.md"), "## Shared rules\n\nBe brief.\n");

        Synced(none, target, "v1.2.3", insertBlock: true);
        Synced(Service, target, "2026.183.4", insertBlock: true);

        Assert.Equal(["acme-fixture-build"], Skills(target));
    }

    [Fact]
    public void A_skill_that_does_not_name_itself_is_refused_and_nothing_is_written()
    {
        var target = Adopted("misnamed");
        var tier = _work.Copy(Shared, "misnamed-tier");
        var skill = Path.Combine(tier, "skills/create-pr/SKILL.md");
        Write(skill, Read(skill).Replace("name: create-pr", "name: acme-create-pr", StringComparison.Ordinal));
        var before = TreeHash(target);

        AssertRefused(Sync(tier, target, "v1.2.4"), "The skill create-pr does not name itself in its front matter, as 'name: create-pr'");

        Assert.Equal(before, TreeHash(target));
    }

    [Theory]
    [InlineData("agent-standards/2")]
    [InlineData("other-agent-standards/2")]
    public void A_state_in_either_name_of_the_format_is_read_and_the_next_sync_writes_the_name_out(string format)
    {
        var target = Adopted("state");
        var path = Path.Combine(target, AgentText.StatePath);
        File.WriteAllText(path, Read(path).Replace("\"agent-standards/2\"", $"\"{format}\"", StringComparison.Ordinal));

        AssertPasses(target);
        Synced(Shared, target, "v1.2.3");

        Assert.Equal("agent-standards/2", (string?)State(target)["format"]);
        AssertPasses(target);
    }

    [Theory]
    [InlineData("agent-standards/3")]
    [InlineData("other/2")]
    [InlineData(null)]
    public void A_state_in_another_format_or_with_none_is_refused(string? format)
    {
        var target = Adopted("unknown-state");
        var state = State(target);
        if (format is null)
        {
            state.Remove("format");
        }
        else
        {
            state["format"] = format;
        }

        Write(Path.Combine(target, AgentText.StatePath), state.ToJsonString());

        AssertFails(target, $"is in format '{format}'");
        AssertRefused(Sync(Shared, target, "v1.2.4"), $"is in format '{format}'");
    }

    [Fact]
    public void Dropping_a_skill_removes_both_copies_and_its_empty_folders_and_nothing_else()
    {
        var target = Adopted("dropped");
        Write(Path.Combine(target, ".agents/skills/local-skill/SKILL.md"), "---\nname: local-skill\ndescription: Local.\n---\n");
        var skills = SharedSkills;
        SetWorkflowsPin(target, "v1.2.4");

        Synced(Shared, target, "v1.2.4", false, [.. skills.Skip(1)]);

        Assert.False(Directory.Exists(Path.Combine(target, $".agents/skills/{skills[0]}")));
        Assert.False(Directory.Exists(Path.Combine(target, $".claude/skills/{skills[0]}")));
        Assert.True(File.Exists(Path.Combine(target, ".agents/skills/local-skill/SKILL.md")));
        AssertPasses(target);
        AssertRefused(Sync(Shared, target, "v1.2.4", false, "acme-missing"), "Unknown skill");
    }

    [Fact]
    public void Skills_given_as_one_space_separated_value_are_each_copied()
    {
        var target = Adopted("listed");
        var skills = SharedSkills;

        Synced(Shared, target, "v1.2.3", false, string.Join(' ', skills.Take(2)));

        Assert.Equal(skills.Take(2), Skills(target));
    }

    [Fact]
    public void A_second_tier_is_refused_until_the_repository_adopts_it()
    {
        var target = Adopted("second");
        SetPackagePin(target, "2026.183.4");

        AssertRefused(Sync(Service, target, "2026.183.4"), "no acme-org/code agents:dotnet-service block.*--insert-block");
    }

    [Fact]
    public void A_tier_cannot_overwrite_another_tiers_copies()
    {
        var target = Adopted("collision");
        SetPackagePin(target, "2026.183.4");
        var collider = _work.CopyTier(Service, "collider", manifest =>
        {
            manifest["tier"] = "collider";
            manifest["guides"] = new JsonObject { ["docs/agents/domain.md"] = "docs/agents/conventions.md" };
            manifest["skills"] = new JsonArray();
            manifest["optional"] = new JsonObject();
        });

        AssertRefused(Sync(collider, target, "2026.183.4", insertBlock: true), @"would overwrite docs/agents/conventions\.md, which acme-org/standards agents:shared copied");
    }

    [Fact]
    public void The_sync_says_when_the_pin_and_the_copies_will_not_match()
    {
        var target = _work.NewTarget("unpinned");

        var unpinned = Sync(Shared, target, "v1.2.3", insertBlock: true);
        SetWorkflowsPin(target, "v1.2.2");
        var behind = Sync(Shared, target, "v1.2.3");

        Assert.Contains("This repository pins no version of acme-org/standards agents:shared: it has no `uses: acme-org/standards/<path>@<commit> # vX.Y.Z` line under .github. check-agent-standards fails until it pins v1.2.3.", unpinned.Text, StringComparison.Ordinal);
        Assert.Contains("This repository pins acme-org/standards v1.2.2, on .github/workflows/ci.yml:4. check-agent-standards fails until the pin and the copies match.", behind.Text, StringComparison.Ordinal);
        Assert.Contains($"Copied acme-org/standards agents:shared at v1.2.3 into {target}: its block in AGENTS.md, {(2 * SharedSkills.Count) + SharedGuides.Count} files, 0 removed.", behind.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_in_process_entry_point_copies_a_tier_as_the_command_does()
    {
        var command = _work.NewTarget("command");
        var call = _work.NewTarget("call");
        Synced(Shared, command, "v1.2.3", insertBlock: true);
        using var log = new StringWriter();

        TierSync.Run(new TierSyncRequest(Shared, call, "v1.2.3", [], InsertBlock: true), log);

        Assert.Equal(TreeHash(command), TreeHash(call));
        Assert.StartsWith("Copied acme-org/standards agents:shared at v1.2.3 into ", log.ToString(), StringComparison.Ordinal);
        Assert.Throws<AgentStandardsException>(() => TierSync.Run(new TierSyncRequest(Shared, _work.NewTarget("unadopted"), "v1.2.3", [], InsertBlock: false), log));
    }

    private static IEnumerable<string?> Skills(string target) =>
        Directory.EnumerateDirectories(Path.Combine(target, ".claude/skills")).Select(Path.GetFileName).Order(StringComparer.Ordinal);

    private string Adopted(string name)
    {
        var target = _work.NewTarget(name);
        SetWorkflowsPin(target, "v1.2.3");
        Synced(Shared, target, "v1.2.3", insertBlock: true);
        return target;
    }
}
