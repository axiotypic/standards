using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Standards.Tiers;

namespace Standards.Tests.Tiers;

/// <summary>What a command run left: its exit code, and its log with any error annotation's message.</summary>
internal sealed record CommandRun(int ExitCode, string Text)
{
    public bool Passed => ExitCode == 0;
}

/// <summary>
/// A temporary folder of trial repositories and tiers for the agent standards tests, deleted with
/// it, and the commands run against them as an action runs them: the whole command line, in memory.
/// </summary>
internal sealed partial class StandardsWork : IDisposable
{
    private const string AgentsText = "# Agent instructions\n\nRepository rules.\n";

    public StandardsWork()
    {
        Root = Path.Combine(Path.GetTempPath(), $"agent-standards-tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    /// <summary>
    /// The trial shared tier. It stands for one of this repository's own, in the format they use,
    /// so that a change to the standards themselves changes no test of the tool.
    /// </summary>
    public static string Shared => Path.Combine(RepositoryFiles.Fixtures, "agent-standards", "shared");

    /// <summary>The trial .NET service tier, laid out as a package that carries a tier is, in the first format.</summary>
    public static string Service => Path.Combine(RepositoryFiles.Fixtures, "agent-standards", "dotnet-service");

    /// <summary>A commit in <paramref name="format"/> that no repository has, as a fixture's pin names.</summary>
    public static string PinnedCommit(string format = ObjectFormat.Sha256) =>
        string.Concat(Enumerable.Repeat("0123456789abcdef", 4))[..ObjectFormat.Length(format)];

    public string Root { get; }

    public string this[string name] => Path.Combine(Root, name);

    /// <summary>The options of a trial repository: the prefix it gives every tier's skills, and nothing asked for.</summary>
    public const string PrefixOnly = "{ \"skillPrefix\": \"acme-\" }\n";

    /// <summary>A new repository with only an AGENTS.md and the prefix it gives every tier's skills, <c>acme-</c>.</summary>
    public string NewTarget(string name, string agents = AgentsText)
    {
        var path = this[name];
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "AGENTS.md"), agents);
        Write(Path.Combine(path, AgentText.OptionsPath), PrefixOnly);
        return path;
    }

    /// <summary>A copy of a folder, such as a fixture repository or tier.</summary>
    public string Copy(string from, string name)
    {
        var path = this[name];
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(path, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return path;
    }

    /// <summary>The trial shared tier with its skills named as a trial repository knows them.</summary>
    public static TierManifest SharedTier => TierManifest.Read(Shared).Named("acme-");

    /// <summary>A copy of a tier's source with its manifest changed by <paramref name="change"/>.</summary>
    public string CopyTier(string from, string name, Action<JsonObject> change)
    {
        var path = Copy(from, name);
        var manifestPath = Path.Combine(path, "tier.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        change(manifest);
        File.WriteAllText(manifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    public static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public static string Read(string path) => File.ReadAllText(path);

    /// <summary>Pins the shared tier at <paramref name="version"/> with a uses: line of its source, whose commit is in <paramref name="format"/>.</summary>
    public static void SetWorkflowsPin(string target, string version, string format = ObjectFormat.Sha256) =>
        Write(Path.Combine(target, ".github/workflows/ci.yml"), $"jobs:\n  check:\n    steps:\n      - uses: acme-org/standards/actions/check-agent-standards@{PinnedCommit(format)} # {version}\n");

    /// <summary>Pins the .NET service tier at <paramref name="version"/>, through a property unless <paramref name="declared"/> says otherwise.</summary>
    public static void SetPackagePin(string target, string version, string declared = "$(AcmeCoreVersion)") =>
        Write(Path.Combine(target, "Directory.Packages.props"), $"""
            <Project>
              <PropertyGroup>
                <AcmeCoreVersion>{version}</AcmeCoreVersion>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Acme.Core.AgentStandards" Version="{declared}" />
              </ItemGroup>
            </Project>
            """);

    /// <summary>
    /// The hash of every file under <paramref name="path"/>, hidden ones too, or of those in
    /// <paramref name="only"/>, so a test can tell whether anything changed.
    /// </summary>
    public static string TreeHash(string path, IReadOnlyCollection<string>? only = null)
    {
        var lines = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
            .Select(file => (Relative: AgentText.Relative(path, file), File: file))
            .Where(entry => only is null || only.Contains(entry.Relative))
            .OrderBy(entry => entry.Relative, StringComparer.Ordinal)
            .Select(entry => $"{entry.Relative}={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry.File)))}");
        return string.Join('\n', lines);
    }

    /// <summary>Runs <c>standards</c> as a job does, and returns its exit code and log.</summary>
    public static CommandRun Run(params string[] arguments)
    {
        using var job = new FakeJob();
        var exit = job.Run(IsolatedProcessRunner.Instance, arguments);
        var text = (ErrorMessages().Replace(job.Log.ToString(), "${message}") + job.Errors).ReplaceLineEndings("\n");
        return new CommandRun(exit, text);
    }

    /// <summary>Copies a tier with <c>sync</c>.</summary>
    public static CommandRun Sync(string sourceRoot, string targetRoot, string version, bool insertBlock = false, params string[] skills)
    {
        List<string> arguments = ["sync", "--source-root", sourceRoot, "--target-root", targetRoot, "--version", version];
        if (skills.Length > 0)
        {
            arguments.Add("--skills");
            arguments.AddRange(skills);
        }

        if (insertBlock)
        {
            arguments.Add("--insert-block");
        }

        return Run([.. arguments]);
    }

    /// <summary>Copies a tier, failing the test when the sync refuses.</summary>
    public static void Synced(string sourceRoot, string targetRoot, string version, bool insertBlock = false, params string[] skills)
    {
        var run = Sync(sourceRoot, targetRoot, version, insertBlock, skills);
        Assert.True(run.Passed, run.Text);
    }

    /// <summary>Runs <c>check</c>.</summary>
    public static CommandRun Check(string targetRoot) => Run("check", "--target-root", targetRoot);

    public static void AssertPasses(string targetRoot)
    {
        var run = Check(targetRoot);
        Assert.True(run.Passed, run.Text);
    }

    public static void AssertFails(string targetRoot, [StringSyntax(StringSyntaxAttribute.Regex)] string pattern)
    {
        var run = Check(targetRoot);
        Assert.False(run.Passed, $"The check passed: {run.Text}");
        Assert.Matches(pattern, run.Text);
    }

    public static void AssertRefused(CommandRun run, [StringSyntax(StringSyntaxAttribute.Regex)] string pattern)
    {
        Assert.False(run.Passed, $"The command did not refuse: {run.Text}");
        Assert.Matches(pattern, run.Text);
    }

    /// <summary>The blocks in a repository's AGENTS.md.</summary>
    public static IReadOnlyList<AgentBlock> Blocks(string target) => AgentBlocks.AgentsBlocks(Read(Path.Combine(target, "AGENTS.md")));

    /// <summary>A repository's docs/agents/synced.json.</summary>
    public static JsonObject State(string target) => JsonNode.Parse(Read(Path.Combine(target, AgentText.StatePath)))!.AsObject();

    /// <summary>
    /// Each relative link or anchor in the copies of every tier a repository records, and in
    /// AGENTS.md, that does not resolve. Absolute URLs, and links in fenced code or HTML comments,
    /// are not checked.
    /// </summary>
    public static List<string> LinkFailures(string target)
    {
        var failures = new List<string>();
        foreach (var record in SyncedState.Read(target)!.Tiers)
        {
            foreach (var path in record.Files.Select(pair => pair.Key).Append("AGENTS.md"))
            {
                var file = Path.GetFullPath(Path.Combine(target, path));
                if (!File.Exists(file))
                {
                    failures.Add($"{record.Key}: {path} is missing.");
                    continue;
                }

                var text = AgentText.Normalise(File.ReadAllText(file));
                text = FencedCode().Replace(text, string.Empty);
                text = HtmlComment().Replace(text, string.Empty);
                foreach (Match link in MarkdownLink().Matches(text))
                {
                    var href = link.Groups[1].Value;
                    if (AbsoluteUrl().IsMatch(href))
                    {
                        continue;
                    }

                    var parts = href.Split('#', 2);
                    var linked = parts[0].Length > 0 ? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, parts[0])) : file;
                    if (!File.Exists(linked))
                    {
                        failures.Add($"{record.Key}: {path} links to missing '{href}'.");
                        continue;
                    }

                    if (parts.Length == 2 && !Headings().Matches(File.ReadAllText(linked)).Select(heading => Slug(heading.Groups[1].Value)).Contains(parts[1]))
                    {
                        failures.Add($"{record.Key}: {path} links to missing anchor '{href}'.");
                    }
                }
            }
        }

        return failures;
    }

    // As GitHub makes a heading's anchor.
    private static string Slug(string heading) =>
        Whitespace().Replace(NotSlug().Replace(heading.ToLowerInvariant().Replace("`", string.Empty, StringComparison.Ordinal), string.Empty), "-");

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A folder left in the temporary directory fails no test.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // An error annotation's message, so a test matches what the step says, not its escaping.
    [GeneratedRegex(@"^::error[^:\n]*::(?<message>.*)$", RegexOptions.Multiline)]
    private static partial Regex ErrorMessages();

    [GeneratedRegex(@"(?ms)^```.*?^```")]
    private static partial Regex FencedCode();

    [GeneratedRegex(@"(?s)<!--.*?-->")]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"^[a-z]+:", RegexOptions.IgnoreCase)]
    private static partial Regex AbsoluteUrl();

    [GeneratedRegex(@"(?m)^#+\s+(.+?)\s*$")]
    private static partial Regex Headings();

    [GeneratedRegex(@"[^\p{L}\p{Nd}\s_-]")]
    private static partial Regex NotSlug();

    [GeneratedRegex(@"\s")]
    private static partial Regex Whitespace();
}
