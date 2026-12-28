using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Standards.Tests;

/// <summary>
/// The settings stop the tool when a value is missing, so that a gap in one organisation's file
/// never acts on another's repositories, and no part of the tool names an organisation itself. Only
/// the sync's settings can be left out, whole.
/// </summary>
public sealed partial class StandardsSettingsTests : IDisposable
{
    private readonly TemporaryFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    /// <summary>Every value of the file, by its path.</summary>
    public static TheoryData<string> Values => new(
        "format",
        "repository",
        "release",
        "release.app",
        "sync.owners",
        "sync.branch",
        "sync.title");

    [Fact]
    public void Each_value_is_read()
    {
        var settings = StandardsSettings.Read(RepositoryFiles.Settings);

        Assert.Equal("acme-org/standards", settings.Repository);
        Assert.Equal("acme-org-release", settings.ReleaseApp);
        Assert.Equal(["acme-org"], settings.Sync.Owners);
        Assert.Equal("acme-org-standards/agent-standards", settings.Sync.Branch);
        Assert.Equal("ci: take acme-org/standards {version} and its shared standards", settings.Sync.Title);
    }

    [Theory]
    [MemberData(nameof(Values))]
    public void A_missing_value_stops_the_tool_and_is_named(string path)
    {
        var file = Changed((parent, key) => parent.Remove(key), path);

        var refusal = Assert.Throws<CommandException>(() => StandardsSettings.Read(file));

        Assert.Equal($"{file} has no {path}. It has no default: set this repository's value.", refusal.Message);
    }

    [Theory]
    [MemberData(nameof(Values))]
    public void An_empty_value_is_refused(string path)
    {
        var file = Changed((parent, key) => parent[key] = parent[key] is JsonArray ? new JsonArray() : string.Empty, path);

        var refusal = Assert.Throws<CommandException>(() => StandardsSettings.Read(file));

        Assert.Contains(path == "format" ? "is in format ''" : path, refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("repository", "\"acme-org\"", "'acme-org', is not owner/name")]
    [InlineData("repository", "\"acme-org/standards\\n\"", "is not owner/name")]
    [InlineData("repository", "7", "is not text")]
    [InlineData("sync.owners", "[\"acme-org/a\"]", "is not an owner's name")]
    [InlineData("sync.owners", "\"acme-org\"", "must list at least one value")]
    [InlineData("sync.branch", "\"--force\"", "is not a branch name")]
    [InlineData("sync.branch", "\"a/../b\"", "is not a branch name")]
    [InlineData("sync.title", "\"ci: take the standards\"", "is not one line that holds {version} once")]
    [InlineData("sync.title", "\"ci: {version} and {version}\"", "is not one line that holds {version} once")]
    [InlineData("release.app", "\"The App\"", "is not a GitHub App's slug")]
    [InlineData("format", "\"standards/2\"", "is in format 'standards/2'; this tool reads standards/1")]
    public void A_value_of_the_wrong_kind_is_refused(string path, string json, string fragment)
    {
        var file = Changed((parent, key) => parent[key] = JsonNode.Parse(json), path);

        Assert.Contains(fragment, Assert.Throws<CommandException>(() => StandardsSettings.Read(file)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("sync.titel")]
    [InlineData("release.token")]
    public void An_unknown_value_is_refused(string path)
    {
        var file = Changed((parent, key) => parent[key] = "x", path);

        Assert.Equal($"{file} has an unknown value, {path}.", Assert.Throws<CommandException>(() => StandardsSettings.Read(file)).Message);
    }

    [Fact]
    public void A_file_that_is_not_there_not_JSON_or_gives_a_value_twice_is_refused()
    {
        Assert.Contains("STANDARDS_SETTINGS is not set", Refusal(null), StringComparison.Ordinal);
        Assert.Contains("STANDARDS_SETTINGS is not set", Refusal(string.Empty), StringComparison.Ordinal);
        Assert.Contains("does not exist", Refusal(_folder["missing.json"]), StringComparison.Ordinal);
        Assert.Contains("is not valid JSON", Refusal(_folder.Write("broken.json", "{")), StringComparison.Ordinal);
        Assert.Contains("is not a JSON object", Refusal(_folder.Write("list.json", "[]")), StringComparison.Ordinal);
        Assert.Contains("is not valid JSON", Refusal(_folder.Write("twice.json", File.ReadAllText(RepositoryFiles.Settings).Replace("\"release\"", "\"repository\": \"acme-org/a\", \"release\"", StringComparison.Ordinal))), StringComparison.Ordinal);
    }

    [Fact]
    public void A_command_that_uses_a_value_stops_without_the_settings_and_one_that_uses_none_runs()
    {
        using var work = new Tiers.StandardsWork();
        var target = work.NewTarget("target");
        Tiers.StandardsWork.SetWorkflowsPin(target, "v1.2.3");
        Tiers.StandardsWork.Synced(Tiers.StandardsWork.Shared, target, "v1.2.3", insertBlock: true);
        using var job = new FakeJob();
        job.Variables.Remove(StandardsSettings.PathVariable);

        Assert.Equal(0, job.Run(IsolatedProcessRunner.Instance, "check", "--target-root", target));
        Assert.Equal(1, job.Run(IsolatedProcessRunner.Instance, "raise-pins", "--target-root", target, "--version", "v1.3.0", "--commit", Tiers.StandardsWork.PinnedCommit()));
        Assert.Contains("STANDARDS_SETTINGS is not set", job.Log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_named_with_the_command_is_read_in_place_of_the_variables()
    {
        var targets = _folder.Write("targets.json", "{\"targets\":[{\"repository\":\"other-org/a\",\"tiers\":[\"shared\"]}]}");
        var other = Changed((parent, key) => parent[key] = new JsonArray("other-org"), "sync.owners");
        using var job = new FakeJob();
        string[] command = ["targets", "--targets-path", targets, "--repositories", string.Empty];

        Assert.Equal(1, job.Run(IsolatedProcessRunner.Instance, command));
        Assert.Contains("is not a repository of acme-org.", job.Log.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, job.Run(IsolatedProcessRunner.Instance, [.. command, "--settings", other]));
        Assert.Contains("other-org/a", job.Outputs["targets"], StringComparison.Ordinal);
        // Before the subcommand too, and an empty name never falls back to the variable's file.
        Assert.Equal(0, job.Run(IsolatedProcessRunner.Instance, ["--settings", other, .. command]));
        Assert.Equal(1, job.Run(IsolatedProcessRunner.Instance, [.. command, "--settings", string.Empty]));
        Assert.Contains("--settings names no file.", job.Errors.ToString() + job.Log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("acme-org/a", true)]
    [InlineData("Acme-Org/a", true)]
    [InlineData("acme-org-other/a", false)]
    [InlineData("other/acme-org", false)]
    [InlineData("acme-org", false)]
    [InlineData("acme-org/a/b", false)]
    [InlineData("acme-org/a\n", false)]
    public void Only_a_named_owners_repository_is_a_target(string repository, bool owned)
    {
        Assert.Equal(owned, StandardsSettings.Read(RepositoryFiles.Settings).Sync.Owns(repository));
    }

    /// <summary>The settings this repository runs with, which its own releases carry.</summary>
    [Fact]
    public void This_repository_runs_no_sync_so_a_command_that_needs_one_says_what_to_name()
    {
        var own = Path.Combine(RepositoryFiles.Root, "standards.json");
        var targets = _folder.Write("targets.json", "{\"targets\":[{\"repository\":\"acme-org/a\",\"tiers\":[\"shared\"]}]}");
        using var job = new FakeJob();

        Assert.Null(StandardsSettings.Read(own).SyncOrNone);
        Assert.Equal(1, job.Run(IsolatedProcessRunner.Instance, "targets", "--targets-path", targets, "--settings", own));
        Assert.Contains($"{own} has no sync section", job.Log.ToString(), StringComparison.Ordinal);
        Assert.Contains("names its own settings with --settings", job.Log.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// This repository's owner appears in no code, only in comments that give an example, because
    /// other organisations run the same tool.
    /// </summary>
    [Fact]
    public void The_tools_code_names_no_organisation()
    {
        var own = StandardsSettings.Read(Path.Combine(RepositoryFiles.Root, "standards.json"));
        var names = new Regex($@"{Regex.Escape(own.Repository.Split('/')[0])}", RegexOptions.IgnoreCase);
        var source = Path.Combine(RepositoryFiles.Root, "src", "Standards");
        var found = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Where(file => !BuildOutput().IsMatch(Path.GetRelativePath(source, file)))
            .SelectMany(file => File.ReadAllLines(file).Select((line, index) => (Where: $"{Path.GetRelativePath(source, file)}:{index + 1}", Line: line)))
            .Where(entry => !Comment().IsMatch(entry.Line) && names.IsMatch(entry.Line))
            .Select(entry => $"{entry.Where}: {entry.Line.Trim()}");

        Assert.Empty(found);
    }

    private static string Refusal(string? path) => Assert.Throws<CommandException>(() => StandardsSettings.Read(path)).Message;

    /// <summary>The tests' settings with the value at <paramref name="path"/> changed, written to a file.</summary>
    private string Changed(Action<JsonObject, string> change, string path)
    {
        var root = JsonNode.Parse(File.ReadAllText(RepositoryFiles.Settings))!.AsObject();
        var keys = path.Split('.');
        change(keys.Length == 2 ? root[keys[0]]!.AsObject() : root, keys[^1]);
        return _folder.Write("standards.json", root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    [GeneratedRegex(@"^(?:bin|obj)[\\/]")]
    private static partial Regex BuildOutput();

    [GeneratedRegex(@"^\s*//")]
    private static partial Regex Comment();
}
