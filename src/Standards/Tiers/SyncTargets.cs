using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>A repository a sync updates: one entry of its workflow's matrix.</summary>
internal sealed class SyncTarget
{
    [JsonPropertyName("repository")]
    public required string Repository { get; init; }

    /// <summary>The organisation, which the sync's token is asked for in.</summary>
    [JsonPropertyName("owner")]
    public required string Owner { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("base")]
    public required string Base { get; init; }

    [JsonPropertyName("tiers")]
    public required IReadOnlyList<string> Tiers { get; init; }
}

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(List<SyncTarget>))]
internal sealed partial class AgentStandardsJsonContext : JsonSerializerContext;

/// <summary>
/// Lists the repositories a sync updates, as a JSON matrix for its workflow.
/// </summary>
internal static partial class SyncTargets
{
    // Nothing is escaped that JSON does not require.
    private static readonly AgentStandardsJsonContext Json = new(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>
    /// Reads <paramref name="targetsPath"/>, keeps the repositories named in
    /// <paramref name="repositories"/>, comma-separated, when there are any, and refuses one whose
    /// owner <paramref name="settings"/> does not name, so that no slip in the file makes a sync write
    /// to another organisation's repository. Returns the matrix as compact JSON.
    /// </summary>
    public static string Read(string targetsPath, string repositories, StandardsSettings settings, TextWriter log)
    {
        var file = JsonFields.ParseObject(AgentText.Read(targetsPath), targetsPath);
        IEnumerable<JsonNode?> listed = file["targets"] switch
        {
            JsonArray array => array,
            null => [],
            var single => [single],
        };
        var targets = listed.Where(target => target is not null).ToList();
        if (targets.Count == 0)
        {
            // A repository becomes a target once it has adopted the standards (README.md, "Add a
            // repository"); until then a release has nothing to sync.
            log.WriteLine($"{targetsPath} lists no targets, so there is nothing to sync.");
            return "[]";
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matrix = new List<SyncTarget>();
        foreach (var node in targets)
        {
            var target = node as JsonObject ?? throw new AgentStandardsException($"'{JsonFields.Text(node)}' in {targetsPath} is not an object that names a repository.");
            var repository = JsonFields.Text(target["repository"]);
            if (!settings.Sync.Owns(repository))
            {
                throw new AgentStandardsException($"'{repository}' in {targetsPath} is not a repository of {string.Join(" or ", settings.Sync.Owners)}.");
            }

            foreach (var (key, _) in target)
            {
                if (key is not ("repository" or "base" or "tiers"))
                {
                    throw new AgentStandardsException($"{repository} has an unknown key '{key}' in {targetsPath}.");
                }
            }

            if (!seen.Add(repository))
            {
                throw new AgentStandardsException($"{repository} is listed twice in {targetsPath}.");
            }

            var baseBranch = target.ContainsKey("base") ? JsonFields.Text(target["base"]) : "main";
            if (!BasePattern().IsMatch(baseBranch))
            {
                throw new AgentStandardsException($"{repository} has an invalid base '{baseBranch}'.");
            }

            matrix.Add(new SyncTarget
            {
                Repository = repository,
                Owner = repository.Split('/')[0],
                Name = repository.Split('/')[1],
                Base = baseBranch,
                Tiers = Tiers(target, repository, targetsPath),
            });
        }

        var wanted = repositories.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (wanted.Length > 0)
        {
            foreach (var name in wanted.Where(name => !matrix.Exists(target => string.Equals(target.Repository, name, StringComparison.OrdinalIgnoreCase))))
            {
                throw new AgentStandardsException($"{name} is not a target in {targetsPath}.");
            }

            matrix = matrix.Where(target => wanted.Contains(target.Repository, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        return JsonSerializer.Serialize(matrix, Json.ListSyncTarget);
    }

    /// <summary>The tiers a target takes. It has no default: a public repository takes fewer than a private one.</summary>
    private static List<string> Tiers(JsonObject target, string repository, string targetsPath)
    {
        if (target["tiers"] is not JsonArray { Count: > 0 } listed)
        {
            throw new AgentStandardsException($"{repository} lists no tiers in {targetsPath}. Name each tier it takes.");
        }

        var tiers = new List<string>();
        foreach (var name in listed.Select(JsonFields.Text))
        {
            if (!TierManifest.TierPattern().IsMatch(name))
            {
                throw new AgentStandardsException($"{repository}'s tier '{name}' in {targetsPath} is not lowercase letters, digits and hyphens.");
            }

            if (tiers.Contains(name))
            {
                throw new AgentStandardsException($"{repository} lists the tier {name} twice in {targetsPath}.");
            }

            tiers.Add(name);
        }

        return tiers;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_./-]+$", RegexOptions.IgnoreCase)]
    private static partial Regex BasePattern();
}
