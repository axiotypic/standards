using System.Text.Json.Nodes;
using Standards.Tiers;
using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// Two tiers in one repository: the shared tier and the trial .NET service tier with its optional
/// guide and skill, as tests/fixtures/agent-standards/New-TrialTarget.ps1 builds them. Blocks go in
/// tier order, each tier is pinned its own way and checked on its own, optional parts come and go
/// with the repository's options, and one tier's sync leaves the other's copies alone.
/// </summary>
public sealed class TwoTierTests : IDisposable
{
    private readonly StandardsWork _work = new();
    private readonly string _trial;

    public TwoTierTests()
    {
        _trial = Trial(_work, "trial");
    }

    public void Dispose() => _work.Dispose();

    /// <summary>The two-tier trial repository, as New-TrialTarget.ps1 builds it.</summary>
    internal static string Trial(StandardsWork work, string name, string sharedVersion = "v1.2.3", string serviceVersion = "2026.183.4")
    {
        var trial = work.NewTarget(name);
        Write(Path.Combine(trial, ".github/workflows/ci.yml"), $"name: ci\non: pull_request\njobs:\n  agent-standards:\n    runs-on: ubuntu-slim\n    steps:\n      - uses: acme-org/standards/actions/check-agent-standards@0123456789abcdef0123456789abcdef01234567 # {sharedVersion}\n\n");
        SetPackagePin(trial, serviceVersion);
        Write(Path.Combine(trial, AgentText.OptionsPath), "{\n  \"skillPrefix\": \"acme-\",\n  \"tiers\": {\n    \"dotnet-service\": {\n      \"guides\": [\"docs/javascript-package-management.md\"],\n      \"skills\": [\"fixture-vendored\"]\n    }\n  }\n}\n\n");
        Synced(Shared, trial, sharedVersion, insertBlock: true);
        Synced(Service, trial, serviceVersion, insertBlock: true);
        return trial;
    }

    private JsonArray Tiers => State(_trial)["tiers"]!.AsArray();

    [Fact]
    public void The_trial_passes_and_its_links_resolve()
    {
        AssertPasses(_trial);
        Assert.Empty(LinkFailures(_trial));
    }

    [Fact]
    public void The_blocks_follow_the_heading_in_tier_order_before_the_repositorys_rules()
    {
        Assert.Equal(["acme-org/standards agents:shared", "acme-org/code agents:dotnet-service"], Blocks(_trial).Select(block => block.Key));
        var agents = AgentText.Normalise(Read(Path.Combine(_trial, "AGENTS.md")));
        Assert.Matches(@"<!-- END acme-org/standards agents:shared -->\n\n<!-- BEGIN acme-org/code agents:dotnet-service 2026\.183\.4 -->\n## \.NET services\n", agents);
        Assert.Matches(@"<!-- END acme-org/code agents:dotnet-service -->\n\nRepository rules\.\n\z", agents);
    }

    [Fact]
    public void Synced_json_records_both_tiers_in_order_with_each_pin_and_its_copies()
    {
        var tiers = Tiers;
        Assert.Equal(2, tiers.Count);
        Assert.Equal(("shared", "dotnet-service"), ((string?)tiers[0]!["tier"], (string?)tiers[1]!["tier"]));
        var service = tiers[1]!.AsObject();
        Assert.Equal(("acme-org/code", "2026.183.4", "package", "Acme.Core.AgentStandards"), ((string?)service["source"], (string?)service["version"], (string?)service["pin"]!["kind"], (string?)service["pin"]!["package"]));
        foreach (var path in new[] { "docs/logging.md", "docs/agents/domain.md", "docs/javascript-package-management.md", ".agents/skills/acme-fixture-build/SKILL.md", ".claude/skills/fixture-vendored/reference.md" })
        {
            Assert.True(service["files"]!.AsObject().ContainsKey(path), $"The .NET service tier should record {path}.");
            Assert.True(File.Exists(Path.Combine(_trial, path)), $"The .NET service tier should copy {path}.");
        }

        Assert.Matches(@"\A<!-- Copied from acme-org/code docs/logging\.md at 2026\.183\.4\. .* If docs/agents/guides/logging\.md exists, read it too: ", Read(Path.Combine(_trial, "docs/logging.md")));
        Assert.DoesNotContain("Copied from", Read(Path.Combine(_trial, ".claude/skills/fixture-vendored/reference.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void Syncing_both_tiers_again_changes_nothing()
    {
        var before = TreeHash(_trial);

        Synced(Shared, _trial, "v1.2.3");
        Synced(Service, _trial, "2026.183.4");

        Assert.Equal(before, TreeHash(_trial));
    }

    [Fact]
    public void A_workflows_pin_that_differs_fails_its_tier_alone_and_the_highest_pin_counts()
    {
        SetWorkflowsPin(_trial, "v1.2.4");
        AssertFails(_trial, @"acme-org/standards agents:shared is at v1\.2\.3, but this repository pins acme-org/standards v1\.2\.4, on \.github/workflows/ci\.yml:4\. Copy the tier at v1\.2\.4");
        Assert.Contains("PASS: acme-org/code agents:dotnet-service", Check(_trial).Text, StringComparison.Ordinal);

        SetWorkflowsPin(_trial, "v1.2.3");
        File.AppendAllText(Path.Combine(_trial, ".github/workflows/ci.yml"), "      - uses: acme-org/standards/actions/setup-dotnet@fedcba9876543210fedcba9876543210fedcba98 # v1.2.2\n");
        var run = Check(_trial);
        Assert.True(run.Passed, run.Text);
        Assert.Contains("pin, acme-org/standards v1.2.3, on .github/workflows/ci.yml:4, the highest of v1.2.2, v1.2.3", run.Text, StringComparison.Ordinal);

        File.AppendAllText(Path.Combine(_trial, ".github/workflows/other.yml"), "jobs:\n  a:\n    steps:\n      - uses: acme-org/standards/actions/x@fedcba9876543210fedcba9876543210fedcba98 # v1.2.3\n");
        Assert.Contains("pin, acme-org/standards v1.2.3, on .github/workflows/ci.yml:4 and 1 more, the highest of v1.2.2, v1.2.3", Check(_trial).Text, StringComparison.Ordinal);

        Write(Path.Combine(_trial, ".github/workflows/ci.yml"), "jobs:\n  check:\n    steps:\n      - uses: acme-org/standards/actions/check-agent-standards@main\n");
        File.Delete(Path.Combine(_trial, ".github/workflows/other.yml"));
        AssertFails(_trial, @"pins no version of it: it has no `uses: acme-org/standards/<path>@<commit> # vX\.Y\.Z` line under \.github");
    }

    [Fact]
    public void A_package_pin_is_read_from_Directory_Packages_props()
    {
        SetPackagePin(_trial, "2026.183.5");
        AssertFails(_trial, @"acme-org/code agents:dotnet-service is at 2026\.183\.4, but this repository pins Acme\.Core\.AgentStandards 2026\.183\.5 in Directory\.Packages\.props \(Version=""\$\(AcmeCoreVersion\)""\)\. Copy the tier at 2026\.183\.5");

        SetPackagePin(_trial, "2026.183.5", declared: "2026.183.4");
        AssertPasses(_trial);

        SetPackagePin(_trial, "2026.183.4", declared: "$(AcmeAgentStandardsVersion)");
        AssertFails(_trial, @"whose \$\(AcmeAgentStandardsVersion\) the file does not define");

        File.Delete(Path.Combine(_trial, "Directory.Packages.props"));
        AssertFails(_trial, @"pins no version of it: it has no Directory\.Packages\.props");

        Write(Path.Combine(_trial, "Directory.Packages.props"), "<Project><ItemGroup><PackageVersion Include=\"Acme.Core.Other\" Version=\"1.0.0\" /></ItemGroup></Project>");
        AssertFails(_trial, @"no PackageVersion for Acme\.Core\.AgentStandards");

        Write(Path.Combine(_trial, "Directory.Packages.props"), "<Project><ItemGroup><PackageVersion Include=\"Acme.Core.AgentStandards\" Version=\"1\" /><PackageVersion Include=\"acme.core.agentstandards\" Version=\"2\" /></ItemGroup></Project>");
        AssertFails(_trial, @"2 PackageVersion items for Acme\.Core\.AgentStandards in Directory\.Packages\.props");

        Write(Path.Combine(_trial, "Directory.Packages.props"), "<Project><PropertyGroup><A>$(B)</A><B>$(A)</B></PropertyGroup><ItemGroup><PackageVersion Include=\"Acme.Core.AgentStandards\" Version=\"$(A)\" /></ItemGroup></Project>");
        AssertFails(_trial, "whose properties do not resolve");

        Write(Path.Combine(_trial, "Directory.Packages.props"), "<Project><ItemGroup><PackageVersion Include=\"Acme.Core.AgentStandards\" /></ItemGroup></Project>");
        AssertFails(_trial, "with no version");

        Write(Path.Combine(_trial, "Directory.Packages.props"), "<Project>");
        AssertFails(_trial, "Directory.Packages.props, which is not valid XML: ");

        SetPackagePin(_trial, "2026.183.4");
        AssertPasses(_trial);
    }

    [Fact]
    public void A_block_synced_json_does_not_record_fails()
    {
        var agentsPath = Path.Combine(_trial, "AGENTS.md");
        File.WriteAllText(agentsPath, Read(agentsPath).Replace("Repository rules.", "<!-- BEGIN acme-org/other agents:extra 1.0.0 -->\nExtra.\n<!-- END acme-org/other agents:extra -->\n\nRepository rules.", StringComparison.Ordinal));

        AssertFails(_trial, @"acme-org/other agents:extra block that docs/agents/synced\.json does not record");
    }

    [Fact]
    public void Dropping_optional_parts_removes_them_and_nothing_else()
    {
        var sharedFiles = Tiers[0]!["files"]!.AsObject().Select(pair => pair.Key).Append("AGENTS.md").ToList();
        var sharedBefore = TreeHash(_trial, sharedFiles);
        Write(Path.Combine(_trial, AgentText.OptionsPath), "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"dotnet-service\": {} } }");

        Synced(Service, _trial, "2026.183.4");

        Assert.False(File.Exists(Path.Combine(_trial, "docs/javascript-package-management.md")));
        foreach (var folder in new[] { ".agents/skills", ".claude/skills" })
        {
            Assert.False(Directory.Exists(Path.Combine(_trial, $"{folder}/fixture-vendored")), $"{folder}/fixture-vendored should be removed with all its files.");
            Assert.True(File.Exists(Path.Combine(_trial, $"{folder}/acme-fixture-build/SKILL.md")), $"{folder}/acme-fixture-build should stay: it is not optional.");
        }

        Assert.Equal(sharedBefore, TreeHash(_trial, sharedFiles));
        AssertPasses(_trial);
        Assert.Empty(LinkFailures(_trial));
    }

    [Fact]
    public void Asking_for_what_a_tier_does_not_offer_is_refused()
    {
        var options = Path.Combine(_trial, AgentText.OptionsPath);

        Write(options, "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"dotnet-service\": { \"guides\": [\"docs/logging.md\"] } } }");
        AssertRefused(Sync(Service, _trial, "2026.183.4"), "not an optional guide of acme-org/code agents:dotnet-service");
        Write(options, "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"dotnet-service\": { \"skills\": [\"acme-code-review\"] } } }");
        AssertRefused(Sync(Service, _trial, "2026.183.4"), "not an optional skill");
        Write(options, "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"dotnet-service\": { \"skils\": [] } } }");
        AssertRefused(Sync(Service, _trial, "2026.183.4"), "unknown key 'skils'");
        Write(options, "{ \"skillPrefix\": \"acme-\", \"tiers\": {}, \"extra\": 1 }");
        AssertRefused(Sync(Service, _trial, "2026.183.4"), "has an unknown key 'extra'");
    }

    [Fact]
    public void A_new_shared_release_leaves_the_other_tier_alone()
    {
        var serviceFiles = Tiers[1]!["files"]!.AsObject().Select(pair => pair.Key).Where(path => !path.Contains("fixture-vendored", StringComparison.Ordinal) && !path.Contains("javascript", StringComparison.Ordinal)).ToList();
        var serviceBefore = TreeHash(_trial, serviceFiles);
        var serviceBlock = Blocks(_trial).Single(block => block.Tier == "dotnet-service").Text;
        SetWorkflowsPin(_trial, "v1.3.0");

        Synced(Shared, _trial, "v1.3.0");

        Assert.Equal(serviceBefore, TreeHash(_trial, serviceFiles));
        Assert.Equal(serviceBlock, Blocks(_trial).Single(block => block.Tier == "dotnet-service").Text);
        Assert.Equal("v1.3.0", Blocks(_trial).Single(block => block.Tier == "shared").Version);
        AssertPasses(_trial);
    }

    [Fact]
    public void Blocks_go_in_tier_order_whichever_tier_is_adopted_first_and_unlisted_options_are_not_copied()
    {
        var ordered = _work.NewTarget("ordered");
        SetWorkflowsPin(ordered, "v1.2.3");
        SetPackagePin(ordered, "2026.183.4");

        Synced(Service, ordered, "2026.183.4", insertBlock: true);
        Synced(Shared, ordered, "v1.2.3", insertBlock: true);

        Assert.Equal(["shared", "dotnet-service"], Blocks(ordered).Select(block => block.Tier));
        Assert.Matches(@"\A# Agent instructions\n\n<!-- BEGIN acme-org/standards agents:shared v1\.2\.3 -->\n[\s\S]*<!-- END acme-org/standards agents:shared -->\n\n<!-- BEGIN acme-org/code agents:dotnet-service 2026\.183\.4 -->\n[\s\S]*<!-- END acme-org/code agents:dotnet-service -->\n\nRepository rules\.\n\z", Read(Path.Combine(ordered, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(ordered, "docs/javascript-package-management.md")));
        Assert.False(Directory.Exists(Path.Combine(ordered, ".claude/skills/fixture-vendored")));
        AssertPasses(ordered);
        Assert.Empty(LinkFailures(ordered));
    }
}
