using System.Text.Json.Nodes;
using Standards.Tiers;
using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// <c>sync --replaces</c>: a tier that has moved to another repository takes over
/// what its old source copied, in place, and leaves every other tier and the repository's own text alone.
/// </summary>
public sealed class ReplacedTierTests : IDisposable
{
    private const string Old = "acme-org/standards";
    private const string New = "open-org/standards";

    private readonly StandardsWork _work = new();
    private readonly string _moved;

    public ReplacedTierTests()
    {
        _moved = _work.CopyTier(Shared, "moved", manifest => manifest["source"] = New);
    }

    public void Dispose() => _work.Dispose();

    private static CommandRun Replace(string tier, string target, string version, string replaces) =>
        Run("sync", "--source-root", tier, "--target-root", target, "--version", version, "--replaces", replaces);

    private static List<string?> Records(string target) =>
        [.. State(target)["tiers"]!.AsArray().Select(tier => $"{tier!["source"]} {tier["tier"]} {tier["version"]}")];

    /// <summary>The two-tier trial repository with a shared file, a block in another with settings after it, and the new pin.</summary>
    private string Adopted()
    {
        var target = TwoTierTests.Trial(_work, "target");
        var options = JsonNode.Parse(Read(Path.Combine(target, AgentText.OptionsPath)))!;
        options["tiers"]!["shared"] = new JsonObject { ["files"] = new JsonArray(".editorconfig", "cspell-words.yaml") };
        Write(Path.Combine(target, AgentText.OptionsPath), options.ToJsonString());
        Synced(Shared, target, "v1.2.3", insertBlock: true);
        File.AppendAllText(Path.Combine(target, ".editorconfig"), "\n[*.local]\nindent_size = 3\n");
        AssertPasses(target);
        return target;
    }

    [Fact]
    public void Without_replaces_the_files_the_old_source_copied_are_refused()
    {
        var target = Adopted();
        var before = TreeHash(target);

        AssertRefused(Sync(_moved, target, "v2.0.0", insertBlock: true), "acme-org/standards agents:shared");

        Assert.Equal(before, TreeHash(target));
    }

    [Fact]
    public void A_moved_tier_takes_over_its_copies_in_place()
    {
        var target = Adopted();
        var service = State(target)["tiers"]![1]!.ToJsonString();
        var workflow = Path.Combine(target, ".github/workflows/ci.yml");
        Write(workflow, Read(workflow).Replace($"{Old}/", $"{New}/", StringComparison.Ordinal).Replace("v1.2.3", "v2.0.0", StringComparison.Ordinal));

        var run = Replace(_moved, target, "v2.0.0", Old);

        Assert.True(run.Passed, run.Text);
        Assert.Contains("in place of acme-org/standards agents:shared", run.Text, StringComparison.Ordinal);
        Assert.Equal([$"{New} shared v2.0.0", "acme-org/code dotnet-service 2026.183.4"], Records(target));
        Assert.Equal(service, State(target)["tiers"]![1]!.ToJsonString());
        Assert.Equal([$"{New} agents:shared", "acme-org/code agents:dotnet-service"], Blocks(target).Select(block => block.Key));
        Assert.EndsWith("Repository rules.\n", Read(Path.Combine(target, "AGENTS.md")), StringComparison.Ordinal);
        var editorConfig = Read(Path.Combine(target, ".editorconfig"));
        Assert.Equal([$"{New} agents:shared"], AgentBlocks.FileBlocks(editorConfig, ".editorconfig").Where(block => block.Tier == "shared").Select(block => block.Key));
        Assert.EndsWith("\n[*.local]\nindent_size = 3\n", editorConfig, StringComparison.Ordinal);
        Assert.DoesNotContain($"{Old} ", Read(Path.Combine(target, "docs/agents/conventions.md")), StringComparison.Ordinal);
        AssertPasses(target);
        Assert.Empty(LinkFailures(target));

        // The next sync names the source it replaced or not, and changes nothing.
        var after = TreeHash(target);
        Assert.True(Replace(_moved, target, "v2.0.0", Old).Passed);
        Synced(_moved, target, "v2.0.0");
        Assert.Equal(after, TreeHash(target));
    }

    [Fact]
    public void What_the_moved_tier_no_longer_copies_goes()
    {
        var target = Adopted();
        var options = Path.Combine(target, AgentText.OptionsPath);
        Write(options, Read(options).Replace("\".editorconfig\",", string.Empty, StringComparison.Ordinal));
        var fewer = _work.CopyTier(_moved, "fewer", manifest => manifest["guides"]!.AsObject().Remove("docs/triage-labels.md"));

        var run = Replace(fewer, target, "v2.0.0", Old);

        Assert.True(run.Passed, run.Text);
        Assert.False(File.Exists(Path.Combine(target, "docs/agents/triage-labels.md")));
        Assert.Equal("[*.local]\nindent_size = 3\n", Read(Path.Combine(target, ".editorconfig")));
    }

    [Fact]
    public void A_repository_that_never_had_the_old_tier_adopts_the_new_one_as_usual()
    {
        var target = _work.NewTarget("fresh");

        AssertRefused(Replace(_moved, target, "v2.0.0", Old), "--insert-block");
        Synced(_moved, target, "v2.0.0", insertBlock: true);

        Assert.Equal([$"{New} shared v2.0.0"], Records(target));
    }

    [Theory]
    [InlineData("acme-org", "'acme-org', is not owner/name")]
    [InlineData("Open-Org/standards", "open-org/standards agents:shared cannot replace itself")]
    public void A_source_that_is_no_repository_or_the_tiers_own_is_refused(string replaces, string message)
    {
        var target = Adopted();
        var before = TreeHash(target);

        AssertRefused(Replace(_moved, target, "v2.0.0", replaces), message);

        Assert.Equal(before, TreeHash(target));
    }

    [Fact]
    public void A_repository_that_records_both_is_refused()
    {
        var target = Adopted();
        var state = State(target);
        var second = state["tiers"]![0]!.DeepClone();
        second["source"] = New;
        second["files"] = new JsonObject();
        second["blocks"] = new JsonObject();
        state["tiers"]!.AsArray().Add(second);
        Write(Path.Combine(target, AgentText.StatePath), state.ToJsonString());

        AssertRefused(Replace(_moved, target, "v2.0.0", Old), "records both open-org/standards agents:shared and acme-org/standards agents:shared");
    }
}
