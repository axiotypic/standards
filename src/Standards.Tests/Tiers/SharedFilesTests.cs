using System.Text;
using System.Text.Json.Nodes;
using Standards.Tiers;
using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// The shared files a repository opts in to: whole copies, such as cspell-words.yaml and the UTF-16
/// spelling.dic, and the block in .editorconfig, which needs <c>--insert-block</c> the first time.
/// Local settings after a block do not count; an edit to the block, a whole file or its encoding
/// does. Opting out removes what was copied and leaves the repository's own settings.
/// </summary>
public sealed class SharedFilesTests : IDisposable
{
    private readonly StandardsWork _work = new();
    private readonly string _files;

    public SharedFilesTests()
    {
        _files = _work.NewTarget("files");
        SetWorkflowsPin(_files, "v1.2.3");
        Synced(Shared, _files, "v1.2.3", insertBlock: true);
        Write(EditorConfig, "root = true\r\n\r\n[*.cs]\r\ndotnet_diagnostic.CA1000.severity = none\r\n");
        Write(Options, "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"shared\": { \"files\": [\".editorconfig\", \"cspell-words.yaml\", \"spelling.dic\", \".github/ISSUE_TEMPLATE/\"] } } }");
    }

    public void Dispose() => _work.Dispose();

    private string EditorConfig => Path.Combine(_files, ".editorconfig");

    private string Options => Path.Combine(_files, AgentText.OptionsPath);

    [Fact]
    public void A_new_block_needs_insert_block_and_a_refused_sync_changes_nothing()
    {
        var before = TreeHash(_files);

        AssertRefused(Sync(Shared, _files, "v1.2.3"), @"\.editorconfig has no acme-org/standards agents:shared block\. Add it with --insert-block");

        Assert.Equal(before, TreeHash(_files));
    }

    [Fact]
    public void The_files_and_the_block_are_copied_as_asked()
    {
        var run = Sync(Shared, _files, "v1.2.3", insertBlock: true);

        Assert.True(run.Passed, run.Text);
        Assert.Contains("its block in AGENTS.md and in .editorconfig, ", run.Text, StringComparison.Ordinal);
        var editorConfig = AgentText.Normalise(Read(EditorConfig));
        Assert.Matches(@"\A# BEGIN acme-org/standards agents:shared\. Copied from acme-org/standards standards/shared/files/editorconfig\. Change it there; [^\n]*\n# top-most EditorConfig file\nroot = true\n", editorConfig);
        Assert.Matches(@"\n# END acme-org/standards agents:shared\n\nroot = true\n\n\[\*\.cs\]\ndotnet_diagnostic\.CA1000\.severity = none\n\z", editorConfig);
        var wordsSource = AgentText.Normalise(Read(Path.Combine(Shared, "files/cspell-words.yaml")));
        Assert.Equal($"# Copied from acme-org/standards standards/shared/files/cspell-words.yaml. Change it there; the check-agent-standards action fails on local edits.\n{wordsSource}", AgentText.Normalise(Read(Path.Combine(_files, "cspell-words.yaml"))));
        Assert.Equal(File.ReadAllBytes(Path.Combine(Shared, "files/spelling.dic")), File.ReadAllBytes(Path.Combine(_files, "spelling.dic")));
        foreach (var form in new[] { "config.yml", "bug.yml", "feature.yml", "task.yml" })
        {
            Assert.True(File.Exists(Path.Combine(_files, $".github/ISSUE_TEMPLATE/{form}")), $"A folder in the options should copy .github/ISSUE_TEMPLATE/{form}.");
        }
        Assert.False(File.Exists(Path.Combine(_files, ".github/pull_request_template.md")));

        var record = State(_files)["tiers"]![0]!.AsObject();
        Assert.Equal([".editorconfig"], record["blocks"]!.AsObject().Select(pair => pair.Key));
        Assert.True(record["files"]!.AsObject().ContainsKey("cspell-words.yaml"));
        Assert.True(record["files"]!.AsObject().ContainsKey(".github/ISSUE_TEMPLATE/bug.yml"));

        var check = Check(_files);
        Assert.True(check.Passed, check.Text);
        Assert.Contains("its blocks in .editorconfig", check.Text, StringComparison.Ordinal);
        Assert.Empty(LinkFailures(_files));

        var before = TreeHash(_files);
        Synced(Shared, _files, "v1.2.3");
        Assert.Equal(before, TreeHash(_files));
    }

    [Fact]
    public void A_markdown_file_with_front_matter_keeps_it_first()
    {
        Write(Options, "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"shared\": { \"files\": [\".github/pull_request_template.md\"] } } }");
        var tier = _work.Copy(Shared, "front-matter");
        Write(Path.Combine(tier, "files/pull_request_template.md"), "---\ntitle: x\n---\nBody.\n");

        Synced(tier, _files, "v1.2.3");

        Assert.Equal("---\ntitle: x\n---\n\n<!-- Copied from acme-org/standards standards/shared/files/pull_request_template.md. Change it there; the check-agent-standards action fails on local edits. -->\nBody.\n", Read(Path.Combine(_files, ".github/pull_request_template.md")));
        AssertPasses(_files);
    }

    [Fact]
    public void A_release_that_does_not_change_the_shared_files_leaves_them_as_they_are()
    {
        Synced(Shared, _files, "v1.2.3", insertBlock: true);
        string[] stable = [".editorconfig", "cspell-words.yaml", "spelling.dic", ".github/ISSUE_TEMPLATE/bug.yml"];
        var before = TreeHash(_files, stable);
        SetWorkflowsPin(_files, "v1.2.4");

        Synced(Shared, _files, "v1.2.4");

        Assert.Equal(before, TreeHash(_files, stable));
        AssertPasses(_files);
    }

    [Fact]
    public void Local_settings_after_the_block_pass_and_edits_to_the_block_or_a_whole_file_fail()
    {
        Synced(Shared, _files, "v1.2.3", insertBlock: true);
        File.AppendAllText(EditorConfig, "\n[*.md]\ntrim_trailing_whitespace = false\n");
        AssertPasses(_files);
        var editorConfig = Read(EditorConfig);

        File.WriteAllText(EditorConfig, editorConfig.Replace("max_line_length = 120", "max_line_length = 140", StringComparison.Ordinal));
        AssertFails(_files, @"The acme-org/standards agents:shared block in \.editorconfig has been edited\. .*after its END line");

        File.WriteAllText(EditorConfig, editorConfig.Replace("# END acme-org/standards agents:shared", string.Empty, StringComparison.Ordinal));
        AssertFails(_files, "no '# END acme-org/standards agents:shared' line");

        File.WriteAllText(EditorConfig, editorConfig.Replace("\n[*.md]", "\n# BEGIN acme-org/other agents:extra\nindent_size = 3\n# END acme-org/other agents:extra\n\n[*.md]", StringComparison.Ordinal));
        AssertFails(_files, @"\.editorconfig has a acme-org/other agents:extra block that docs/agents/synced\.json does not record");

        File.Delete(EditorConfig);
        AssertFails(_files, @"\.editorconfig, which holds a acme-org/standards agents:shared block, is missing");
        File.WriteAllText(EditorConfig, editorConfig);

        File.AppendAllText(Path.Combine(_files, "cspell-words.yaml"), "  - localword\n");
        AssertFails(_files, @"cspell-words\.yaml, from acme-org/standards agents:shared, has been edited\. .*remove it from eng/data/agent-standards\.json");
        Synced(Shared, _files, "v1.2.3");
        AssertPasses(_files);
    }

    [Fact]
    public void A_byte_for_byte_copy_saved_in_another_encoding_is_an_edit_but_its_line_endings_are_not()
    {
        Synced(Shared, _files, "v1.2.3", insertBlock: true);
        var dic = Path.Combine(_files, "spelling.dic");
        var text = File.ReadAllText(dic);

        File.WriteAllText(dic, text.Replace("\r\n", "\n", StringComparison.Ordinal), new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        AssertPasses(_files);

        File.WriteAllText(dic, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        AssertFails(_files, @"spelling\.dic, from acme-org/standards agents:shared, has been edited");

        Synced(Shared, _files, "v1.2.3");
        AssertPasses(_files);
    }

    [Fact]
    public void A_block_whose_record_was_removed_is_still_found()
    {
        Synced(Shared, _files, "v1.2.3", insertBlock: true);
        var statePath = Path.Combine(_files, AgentText.StatePath);
        var state = State(_files);
        state["tiers"]![0]!.AsObject().Remove("blocks");
        File.WriteAllText(statePath, state.ToJsonString());

        AssertFails(_files, @"\.editorconfig has a acme-org/standards agents:shared block that docs/agents/synced\.json does not record");
    }

    [Fact]
    public void A_block_source_holding_a_marker_line_is_refused_before_anything_is_written()
    {
        Synced(Shared, _files, "v1.2.3", insertBlock: true);
        var marked = _work.Copy(Shared, "marked");
        File.AppendAllText(Path.Combine(marked, "files/editorconfig"), "# END acme-org/standards agents:shared\n[*.md]\nindent_size = 8\n");
        SetWorkflowsPin(_files, "v1.2.5");
        var before = TreeHash(_files);

        AssertRefused(Sync(marked, _files, "v1.2.5"), "holds a '# BEGIN' or '# END' agents marker line");

        Assert.Equal(before, TreeHash(_files));
    }

    [Fact]
    public void Asking_for_a_file_the_tier_does_not_offer_is_refused()
    {
        Write(Options, "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"shared\": { \"files\": [\"docs/agents/conventions.md\"] } } }");
        AssertRefused(Sync(Shared, _files, "v1.2.3"), "not an optional file or block of acme-org/standards agents:shared");

        Write(Options, "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"shared\": { \"files\": [\".github/missing/\"] } } }");
        AssertRefused(Sync(Shared, _files, "v1.2.3"), "nor a folder holding one");
    }

    [Fact]
    public void Opting_out_removes_the_block_leaving_the_repositorys_settings_and_the_whole_files()
    {
        Synced(Shared, _files, "v1.2.3", insertBlock: true);
        File.AppendAllText(EditorConfig, "\n[*.md]\ntrim_trailing_whitespace = false\n");
        Write(Options, "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"shared\": { \"files\": [\"spelling.dic\"] } } }");

        var run = Sync(Shared, _files, "v1.2.3");

        Assert.True(run.Passed, run.Text);
        Assert.Equal("root = true\n\n[*.cs]\ndotnet_diagnostic.CA1000.severity = none\n\n[*.md]\ntrim_trailing_whitespace = false\n", AgentText.Normalise(Read(EditorConfig)));
        Assert.False(File.Exists(Path.Combine(_files, "cspell-words.yaml")));
        Assert.False(Directory.Exists(Path.Combine(_files, ".github/ISSUE_TEMPLATE")));
        Assert.True(File.Exists(Path.Combine(_files, ".github/workflows/ci.yml")));
        Assert.False(State(_files)["tiers"]![0]!.AsObject().ContainsKey("blocks"));
        Assert.Contains(", 6 removed.", run.Text, StringComparison.Ordinal);
        AssertPasses(_files);
    }

    [Fact]
    public void A_file_that_held_only_the_block_goes_with_it()
    {
        var only = _work.NewTarget("block-only");
        SetWorkflowsPin(only, "v1.2.3");
        Write(Path.Combine(only, AgentText.OptionsPath), "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"shared\": { \"files\": [\".editorconfig\"] } } }");

        Synced(Shared, only, "v1.2.3", insertBlock: true);
        Assert.Matches(@"\A# BEGIN [^\n]*\n[\s\S]*\n# END acme-org/standards agents:shared\n\z", Read(Path.Combine(only, ".editorconfig")));
        AssertPasses(only);

        Write(Path.Combine(only, AgentText.OptionsPath), PrefixOnly);
        Synced(Shared, only, "v1.2.3");
        Assert.False(File.Exists(Path.Combine(only, ".editorconfig")));
    }

    [Fact]
    public void Tiers_may_not_overlap_but_two_tiers_blocks_share_a_file_in_tier_order()
    {
        var only = _work.NewTarget("overlap");
        SetWorkflowsPin(only, "v1.2.3");
        SetPackagePin(only, "2026.183.4");
        Write(Path.Combine(only, AgentText.OptionsPath), "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"shared\": { \"files\": [\".editorconfig\"] } } }");
        Synced(Shared, only, "v1.2.3", insertBlock: true);

        var whole = _work.CopyTier(Service, "whole-editorconfig", manifest =>
        {
            manifest["tier"] = "whole";
            manifest["order"] = 30;
            manifest["guides"] = new JsonObject();
            manifest["skills"] = new JsonArray();
            manifest["optional"] = new JsonObject();
            manifest["files"] = new JsonObject { ["docs/logging.md"] = ".editorconfig" };
        });
        AssertRefused(Sync(whole, only, "2026.183.4", insertBlock: true), @"would overwrite \.editorconfig, which holds a acme-org/standards agents:shared block");

        var serviceBlock = _work.CopyTier(Service, "service-block", manifest =>
        {
            manifest["tier"] = "service-block";
            manifest["order"] = 30;
            manifest["guides"] = new JsonObject();
            manifest["skills"] = new JsonArray();
            manifest["optional"] = new JsonObject();
            manifest["blocks"] = new JsonObject { ["docs/logging.md"] = ".editorconfig" };
        });
        Synced(serviceBlock, only, "2026.183.4", insertBlock: true);
        Assert.Equal(["acme-org/standards agents:shared", "acme-org/code agents:service-block"], AgentBlocks.FileBlocks(Read(Path.Combine(only, ".editorconfig")), ".editorconfig").Select(block => block.Key));
        AssertPasses(only);

        var blockOverWhole = _work.CopyTier(Service, "block-over-whole", manifest =>
        {
            manifest["tier"] = "block-over-whole";
            manifest["order"] = 40;
            manifest["guides"] = new JsonObject();
            manifest["skills"] = new JsonArray();
            manifest["optional"] = new JsonObject();
            manifest["blocks"] = new JsonObject { ["docs/logging.md"] = "docs/agents/domain.yml" };
        });
        Write(Path.Combine(only, AgentText.OptionsPath), "{ \"skillPrefix\": \"acme-\", \"tiers\": { \"shared\": { \"files\": [\".editorconfig\", \"cspell-words.yaml\"] } } }");
        Synced(Shared, only, "v1.2.3");
        var cspellBlock = _work.CopyTier(blockOverWhole, "cspell-block", manifest => manifest["blocks"] = new JsonObject { ["docs/logging.md"] = "cspell-words.yaml" });
        AssertRefused(Sync(cspellBlock, only, "2026.183.4", insertBlock: true), @"would put a block in cspell-words\.yaml, which acme-org/standards agents:shared copied whole");
    }
}
