using System.Text;
using System.Text.RegularExpressions;
using Standards.Tiers;

namespace Standards.Tests.Tiers;

/// <summary>
/// A tier's manifest: the two formats, the prefix a repository gives its skills, and what is refused.
/// Each trial tier, and the tier this repository publishes, follows its own rules: its manifest names
/// every skill, its block stays under its limit, and each skill's front matter names it.
/// </summary>
public sealed partial class TierRulesTests
{
    public static TheoryData<string> Tiers => new(
        StandardsWork.Shared,
        StandardsWork.Service,
        Path.Combine(RepositoryFiles.Root, "standards", "shared"));

    [Fact]
    public void Sorted_tier_paths_use_lowercase_first_to_break_a_case_tie()
    {
        string[] names = ["Abc", "a.b", "abC", "a_b", "abc", "a-b"];
        Assert.Equal(["a_b", "a-b", "a.b", "abc", "abC", "Abc"], names.Order(NameOrder.Instance));
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void A_tiers_block_stays_under_its_limit(string source)
    {
        var tier = TierManifest.Read(source);
        var block = AgentText.Normalise(File.ReadAllText(Path.Combine(source, tier.BlockPath)));

        Assert.True(Encoding.UTF8.GetByteCount(block.Trim('\n')) <= tier.MaxBytes, $"The {tier.Key} block is over {tier.MaxBytes} bytes; move detail into a guide or skill.");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public void A_tier_lists_every_skill_in_its_folder_and_each_names_itself(string source)
    {
        var tier = TierManifest.Read(source);
        // A tier with no skills has no folder for them.
        var skills = new DirectoryInfo(Path.Combine(source, tier.SkillsPath));
        var folders = skills.Exists ? skills.EnumerateDirectories().Select(folder => folder.Name).Order(StringComparer.Ordinal).ToList() : [];

        Assert.Equal(folders, tier.Skills.Select(skill => skill.Source).Order(StringComparer.Ordinal).ToList());
        foreach (var skill in tier.Skills)
        {
            var text = File.ReadAllText(Path.Combine(source, $"{tier.SkillsPath}/{skill.Source}/SKILL.md")).ReplaceLineEndings("\n");
            var front = FrontMatter().Match(text);
            Assert.True(front.Success, $"{tier.Key}'s {skill.Source}/SKILL.md has no front matter.");
            Assert.Matches($"(?m)^name: {Regex.Escape(skill.Source)}$", front.Groups[1].Value);
            var description = Description().Match(front.Groups[1].Value);
            Assert.True(description.Success && description.Groups[1].Value.Length <= 1024, $"{tier.Key}'s {skill.Source}/SKILL.md needs a description of at most 1024 characters.");
        }
    }

    [Theory]
    [InlineData("acme-agent-tier/1")]
    [InlineData("other-agent-tier/1")]
    public void The_first_format_is_read_under_any_organisations_name_and_its_skills_keep_theirs(string format)
    {
        using var work = new StandardsWork();
        var tier = TierManifest.Read(work.CopyTier(StandardsWork.Service, "first", manifest => manifest["format"] = format)).Named("other-");

        Assert.Equal(string.Empty, tier.SkillPrefix);
        Assert.All(tier.Skills, skill => Assert.Equal(skill.Source, skill.Name));
    }

    [Fact]
    public void A_prefix_goes_before_each_skills_name()
    {
        var tier = StandardsWork.SharedTier;

        Assert.Equal(["code-review", "create-issue", "create-pr"], tier.Skills.Select(skill => skill.Source));
        Assert.Equal(["acme-code-review", "acme-create-issue", "acme-create-pr"], tier.Skills.Select(skill => skill.Name));
    }

    [Theory]
    // The format before this one, in which the tier chose the prefix.
    [InlineData("agent-tier/2", "is in format 'agent-tier/2'; this sync reads agent-tier/3")]
    [InlineData("agent-tier/4", "is in format 'agent-tier/4'; this sync reads agent-tier/3")]
    [InlineData("acme-agent-tier/2", "is in format 'acme-agent-tier/2'")]
    [InlineData("agent-tier/3", "has an unknown key 'skillPrefix'")]
    [InlineData("acme-agent-tier/1", "has an unknown key 'skillPrefix'")]
    public void A_manifest_in_another_format_or_that_chooses_a_prefix_is_refused(string format, string fragment)
    {
        using var work = new StandardsWork();
        var tier = work.CopyTier(StandardsWork.Shared, "prefixes", manifest =>
        {
            manifest["format"] = format;
            manifest["skillPrefix"] = "acme-";
        });

        var refusal = Assert.Throws<AgentStandardsException>(() => TierManifest.Read(tier));
        Assert.Contains(fragment, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_block_in_a_file_that_takes_no_hash_comments_is_refused()
    {
        using var work = new StandardsWork();
        var tier = work.CopyTier(StandardsWork.Service, "json-block", manifest =>
        {
            manifest["tier"] = "json-block";
            manifest["blocks"] = new System.Text.Json.Nodes.JsonObject { ["docs/logging.md"] = "settings.json" };
        });

        var refusal = Assert.Throws<AgentStandardsException>(() => TierManifest.Read(tier));
        Assert.Contains("needs a file that takes # comments", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_parts_with_one_target_are_refused()
    {
        using var work = new StandardsWork();
        var tier = work.CopyTier(StandardsWork.Service, "twice", manifest =>
        {
            manifest["tier"] = "twice";
            manifest["files"] = new System.Text.Json.Nodes.JsonObject { ["docs/logging.md"] = "docs/agents/domain.md" };
        });

        var refusal = Assert.Throws<AgentStandardsException>(() => TierManifest.Read(tier));
        Assert.Contains("copies two parts to docs/agents/domain.md", refusal.Message, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\A---\n([\s\S]*?)\n---\n")]
    private static partial Regex FrontMatter();

    [GeneratedRegex(@"(?m)^description: (.+)$")]
    private static partial Regex Description();
}
