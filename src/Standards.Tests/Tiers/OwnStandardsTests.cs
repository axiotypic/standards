using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Standards.Tiers;
using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// The tier this repository publishes, in standards/shared, follows its own rules: it lists what its
/// folder holds, it names no organisation, every link resolves in a repository that takes it alone,
/// and this repository's own copies match it. Nothing here links to a repository that may be private.
/// </summary>
public sealed partial class OwnStandardsTests
{
    private static readonly StandardsSettings Settings = StandardsSettings.Read(Path.Combine(RepositoryFiles.Root, "standards.json"));

    private static readonly string[] CopiedFiles = ["AGENTS.md", "eng/data/agent-standards.json", ".github/pull_request_template.md"];

    private static readonly string[] CopiedFolders = [".agents/skills", ".claude/skills", "docs/agents", ".github/ISSUE_TEMPLATE"];

    private static readonly string Shared = Path.Combine(RepositoryFiles.Root, "standards", "shared");

    [Fact]
    public void The_shared_tier_is_the_only_one_here_and_comes_before_an_organisations_own()
    {
        var tier = TierManifest.Read(Assert.Single(Directory.GetDirectories(Path.Combine(RepositoryFiles.Root, "standards"))));

        Assert.Equal((Settings.Repository, "shared", "workflows", 3072, 10), (tier.Source, tier.Tier, tier.Pin.Kind, tier.MaxBytes, tier.Order));
    }

    [Fact]
    public void It_lists_every_guide_and_file_in_its_folder_and_every_file_is_optional()
    {
        var tier = TierManifest.Read(Shared);

        Assert.Equal(Files(Shared, "docs"), tier.Guides.Select(guide => guide.Source).Order(StringComparer.Ordinal));
        Assert.All(tier.Guides, guide => Assert.Equal($"docs/agents/{Path.GetFileName(guide.Source)}", guide.Target));
        var parts = tier.Files.Concat(tier.Blocks).ToList();
        Assert.Equal(Files(Shared, "files"), parts.Select(part => part.Source).Order(StringComparer.Ordinal));
        Assert.All(parts, part => Assert.True(part.Optional, $"{part.Source} should be optional, so a release forces it on no repository."));
    }

    /// <summary>The owner is in the manifest and in the link that says where to change the block, and nowhere else.</summary>
    [Fact]
    public void It_names_this_repository_only_as_its_source()
    {
        var source = $"https://github.com/{Settings.Repository}/tree/main/standards/shared";
        var owner = Settings.Repository.Split('/')[0];

        Assert.Contains($"[source]({source})", File.ReadAllText(Path.Combine(Shared, "instructions/AGENTS.block.md")), StringComparison.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Shared, "*", SearchOption.AllDirectories).Where(file => Path.GetFileName(file) != "tier.json"))
        {
            // Reads a byte order mark, so spelling.dic is read as the UTF-16 it is.
            var text = File.ReadAllText(file).Replace(source, string.Empty, StringComparison.Ordinal);
            Assert.False(text.Contains(owner, StringComparison.OrdinalIgnoreCase), $"{AgentText.Relative(Shared, file)} names {owner}.");
        }
    }

    [Fact]
    public void Its_skills_have_no_prefix_until_a_repository_chooses_one()
    {
        var tier = TierManifest.Read(Shared);

        Assert.Equal(["code-review", "create-issue", "create-pr", "resolve-issue"], tier.Skills.Select(skill => skill.Source).Order(StringComparer.Ordinal));
        Assert.All(tier.Named(TierOptions.SkillPrefix(RepositoryFiles.Root)).Skills, skill => Assert.Equal($"standards-{skill.Source}", skill.Name));
    }

    [Fact]
    public void The_editorconfig_block_holds_root_and_formatting_and_defines_what_its_rules_use()
    {
        var editorConfig = File.ReadAllText(Path.Combine(Shared, "files/editorconfig"));

        Assert.Matches("(?m)^root = true$", editorConfig);
        // Severities, a repository's paths and a copyright notice stay in each repository.
        Assert.DoesNotMatch(@"dotnet_diagnostic\.|spelling_exclusion_path|file_header_template", editorConfig);
        // Roslyn reads a severity only on a code-style option. On a formatting option it discards the whole value.
        Assert.DoesNotMatch(@"(?m)^(csharp_(indent|new_line|preserve_single_line|space)|dotnet_(separate_import|sort_system))_[^#\n]*:", editorConfig);
        foreach (Match use in NamingRule().Matches(editorConfig))
        {
            var prefix = use.Groups["kind"].Value == "style" ? "dotnet_naming_style" : "dotnet_naming_symbols";
            Assert.True(Regex.IsMatch(editorConfig, $@"(?m)^{prefix}\.{Regex.Escape(use.Groups["name"].Value)}\."), $"The .editorconfig block uses {prefix} {use.Groups["name"].Value} but does not define it.");
        }
    }

    [Fact]
    public void The_list_of_spelling_words_names_no_other_file_so_it_works_alone() =>
        Assert.DoesNotMatch(@"(?m)^\s*(dictionaryDefinitions|dictionaries|import)\s*:|\bpath\s*:", File.ReadAllText(Path.Combine(Shared, "files/cspell-words.yaml")));

    [Fact]
    public void Spelling_dic_is_UTF_16_with_a_byte_order_mark_as_Visual_Studio_needs()
    {
        var bytes = File.ReadAllBytes(Path.Combine(Shared, "files/spelling.dic"));

        Assert.True(bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xFE);
    }

    [Theory]
    [InlineData("files/PSScriptAnalyzerSettings.psd1", @"MaximumLineLength = (\d+)")]
    [InlineData("files/markdownlint-base.yaml", @"line_length: (\d+)")]
    [InlineData("files/ruff-base.toml", @"line-length = (\d+)")]
    [InlineData("files/prettierrc.yaml", @"printWidth: (\d+)")]
    [InlineData("files/swift-format.json", @"""lineLength"": (\d+)")]
    public void Each_languages_line_limit_is_the_one_in_editorconfig(string path, string pattern)
    {
        var limit = Regex.Match(File.ReadAllText(Path.Combine(Shared, "files/editorconfig")), @"(?m)^max_line_length = (\d+)$").Groups[1].Value;

        Assert.NotEmpty(limit);
        Assert.Equal(limit, Regex.Match(File.ReadAllText(Path.Combine(Shared, path)), pattern).Groups[1].Value);
    }

    [Theory]
    [InlineData("PSScriptAnalyzerSettings.psd1")]
    [InlineData("eng/analyzers.globalconfig")]
    [InlineData("ruff-base.toml")]
    [InlineData(".prettierrc.yaml")]
    public void A_copy_of_a_languages_settings_says_where_to_change_it(string target)
    {
        using var work = new StandardsWork();
        var repository = work.NewTarget("language");
        Write(repository, "eng/data/agent-standards.json", $"{{ \"skillPrefix\": \"abc-\", \"tiers\": {{ \"shared\": {{ \"files\": [\"{target}\"] }} }} }}");

        AssertPasses(Sync(Shared, repository, "v1.0.0", insertBlock: true));

        Assert.StartsWith($"# Copied from {Settings.Repository} standards/shared/files/", File.ReadAllText(Path.Combine(repository, target)), StringComparison.Ordinal);
    }

    /// <summary>The note that the sync adds needs a comment, which it does not write in JSON, so these hold their own.</summary>
    [Theory]
    [InlineData("files/tsconfig-base.json")]
    [InlineData("files/oxlintrc-base.json")]
    public void TypeScript_settings_say_that_they_are_a_copy_and_use_no_other_file(string path)
    {
        var text = File.ReadAllText(Path.Combine(Shared, path));
        var settings = JsonNode.Parse(text, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip })!.AsObject();

        Assert.Contains(AgentText.StatePath, text, StringComparison.Ordinal);
        Assert.All(["extends", "references", "files", "include", "jsPlugins"], key => Assert.False(settings.ContainsKey(key), $"{path} has {key}."));
    }

    [Fact]
    public void Swift_settings_say_that_they_are_a_copy_and_indent_as_editorconfig_does()
    {
        var text = File.ReadAllText(Path.Combine(Shared, "files/swift-format.json"));
        var settings = JsonNode.Parse(text, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip })!;
        var editor = File.ReadAllText(Path.Combine(Shared, "files/editorconfig"));

        Assert.Contains(AgentText.StatePath, text, StringComparison.Ordinal);
        Assert.Equal(Regex.Match(editor, @"(?m)^\[\*\.swift\]\r?\nindent_size = (\d+)").Groups[1].Value, settings["indentation"]!["spaces"]!.ToString());
    }

    /// <summary>The sync adds no note to Kotlin, so these hold their own. The guide lists the names that they look up.</summary>
    [Theory]
    [InlineData("files/kotlin-library.gradle.kts")]
    [InlineData("files/ktlint.gradle.kts")]
    [InlineData("files/CheckAndroidApi.kt")]
    public void Kotlin_build_files_say_that_they_are_a_copy_and_the_guide_lists_the_libraries_they_name(string path)
    {
        var text = File.ReadAllText(Path.Combine(Shared, path));
        var guide = AgentText.Normalise(File.ReadAllText(Path.Combine(Shared, "docs/kotlin.md")));

        Assert.Contains(AgentText.StatePath, text, StringComparison.Ordinal);
        Assert.All(Regex.Matches(text, @"findLibrary\(""([^""]+)""\)"), library => Assert.Contains($"\n{library.Groups[1].Value} = ", guide, StringComparison.Ordinal));
    }

    [Fact]
    public void The_baseline_of_versions_has_the_cspell_that_the_spelling_script_takes()
    {
        var versions = JsonNode.Parse(File.ReadAllText(Path.Combine(Shared, "versions.json")))!["versions"]!.AsObject();

        Assert.Equal(["node", "pnpm", "dotnet", "python", "cspell", "typescript", "oxlint", "prettier", "swift", "gradle", "kotlin", "ktlint"], versions.Select(version => version.Key));
        Assert.All(versions, version => Assert.Matches(@"^\d+(\.\d+){1,2}$", (string)version.Value!));
        Assert.Contains($"cspell {versions["cspell"]}", File.ReadAllText(Path.Combine(Shared, "files/test-spelling.ps1")), StringComparison.Ordinal);
    }

    /// <summary>A public repository takes this tier and no other, and its readers cannot open a private link.</summary>
    [Fact]
    public void It_works_alone_with_all_its_optional_parts_and_every_link_in_the_copies_resolves()
    {
        using var work = new StandardsWork();
        var target = work.NewTarget("alone");
        Write(target, ".github/workflows/ci.yml", $"jobs:\n  a:\n    steps:\n      - uses: {Settings.Repository}/actions/check-agent-standards@{PinnedCommit()} # v1.0.0\n");
        var tier = TierManifest.Read(Shared);
        Write(target, "eng/data/agent-standards.json", new JsonObject
        {
            ["skillPrefix"] = "abc-",
            ["tiers"] = new JsonObject
            {
                [tier.Tier] = new JsonObject
                {
                    ["guides"] = new JsonArray([.. tier.Guides.Where(part => part.Optional).Select(part => (JsonNode)part.Target)]),
                    ["files"] = new JsonArray([.. tier.Files.Concat(tier.Blocks).Select(part => (JsonNode)part.Target)]),
                },
            },
        }.ToJsonString());

        AssertPasses(Sync(Shared, target, "v1.0.0", insertBlock: true));

        AssertPasses(Check(target));
        Assert.Empty(LinkFailures(target));
        Assert.True(File.Exists(Path.Combine(target, ".claude/skills/abc-create-pr/SKILL.md")));
    }

    [Fact]
    public void This_repositorys_own_copies_match_it()
    {
        using var work = new StandardsWork();
        var target = work["own"];
        Directory.CreateDirectory(target);
        foreach (var path in OwnCopies(RepositoryFiles.Root))
        {
            Write(target, path, File.ReadAllBytes(Path.Combine(RepositoryFiles.Root, path)));
        }

        AssertPasses(Sync(Shared, target, "v0.0.0", insertBlock: true));

        Assert.Equal(OwnCopies(RepositoryFiles.Root), OwnCopies(target));
        Assert.All(OwnCopies(target), path => Assert.True(
            File.ReadAllBytes(Path.Combine(RepositoryFiles.Root, path)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(target, path))),
            $"{path} is out of step with standards/. Run eng/update-own-standards.ps1."));
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(Path.Combine(RepositoryFiles.Root, "CLAUDE.md")));
    }

    /// <summary>
    /// Everything here is public, so a link to a repository of somebody's that is not is a mistake,
    /// and may give away its name. A new public one is added to the list.
    /// </summary>
    [Fact]
    public void Nothing_in_this_repository_links_to_a_GitHub_repository_that_may_be_private()
    {
        // cspell's schema, which the word list names, the linter that CI downloads, and the sources of the notices.
        string[] allowed = [Settings.Repository, "streetsidesoftware/cspell", "rhysd/actionlint", "dotnet/roslyn", "dotnet/runtime", "dotnet/sdk", "eclipse-jgit/jgit"];
        // GitHub's own actions, and the owners the examples and tests make up.
        string[] owners = ["actions", "acme-org", "other-org", "another-org", "another", "owner"];
        var links = Directory.EnumerateFiles(RepositoryFiles.Root, "*", SearchOption.AllDirectories)
            .Select(file => AgentText.Relative(RepositoryFiles.Root, file))
            .Where(path => !NotCommitted().IsMatch(path))
            .SelectMany(path => GitHubLink().Matches(File.ReadAllText(Path.Combine(RepositoryFiles.Root, path))).Select(link => (Path: path, Repository: link.Groups["repository"].Value)))
            .ToList();

        Assert.Contains(links, link => link.Repository == Settings.Repository);
        Assert.All(links, link => Assert.True(
            allowed.Contains(link.Repository, StringComparer.OrdinalIgnoreCase) || owners.Contains(link.Repository.Split('/')[0], StringComparer.OrdinalIgnoreCase),
            $"{link.Path} links to {link.Repository}."));
    }

    private static void AssertPasses(CommandRun run) => Assert.True(run.Passed, run.Text);

    // The files a sync writes in this repository, and the two it reads.
    private static List<string> OwnCopies(string root) =>
        [.. CopiedFiles
            .Concat(CopiedFolders.SelectMany(folder => Files(root, folder)))
            .Where(path => File.Exists(Path.Combine(root, path)))
            .Order(StringComparer.Ordinal)];

    private static List<string> Files(string root, string folder)
    {
        var path = Path.Combine(root, folder);
        return !Directory.Exists(path)
            ? []
            : [.. Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Select(file => AgentText.Relative(root, file)).Order(StringComparer.Ordinal)];
    }

    private static void Write(string root, string path, string text) => Write(root, path, Encoding.UTF8.GetBytes(text));

    private static void Write(string root, string path, byte[] bytes)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }

    [GeneratedRegex(@"^\.git/|(?:^|/)(?:bin|obj)/")]
    private static partial Regex NotCommitted();

    // A web address, a uses: line, and owner/name#1, which GitHub makes a link.
    [GeneratedRegex(@"(?:(?<!docs\.)\b(?:github|raw\.githubusercontent)\.com/|\buses:[ \t]*(?!\./)|(?<![\w./-])(?=[\w.-]+/[\w.-]+#\d))(?<repository>[A-Za-z0-9_.-]+/[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*)")]
    private static partial Regex GitHubLink();

    [GeneratedRegex(@"(?m)^dotnet_naming_rule\.[A-Za-z0-9_]+\.(?<kind>style|symbols)[ \t]*=[ \t]*(?<name>[A-Za-z0-9_]+)")]
    private static partial Regex NamingRule();
}
