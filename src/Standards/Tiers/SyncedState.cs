using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>
/// One tier's record in docs/agents/synced.json: its version, how it is pinned, and the hash of its
/// AGENTS.md block, of each block it keeps in a shared file, and of each file it copied.
/// </summary>
internal sealed record TierRecord(
    string Source,
    string Tier,
    int Order,
    string Version,
    TierPin Pin,
    string AgentsBlock,
    IReadOnlyList<KeyValuePair<string, string>> Blocks,
    IReadOnlyList<KeyValuePair<string, string>> Files)
{
    public string Key => AgentText.TierKey(Source, Tier);
}

/// <summary>docs/agents/synced.json: a record per tier.</summary>
internal sealed record SyncedState(IReadOnlyList<TierRecord> Tiers)
{
    /// <summary>
    /// Reads docs/agents/synced.json under <paramref name="targetRoot"/>, or returns null when it is
    /// absent.
    /// </summary>
    public static SyncedState? Read(string targetRoot)
    {
        var path = AgentText.CheckoutPath(targetRoot, AgentText.StatePath);
        if (!File.Exists(path))
        {
            return null;
        }

        var state = JsonFields.ParseObject(AgentText.Read(path), AgentText.StatePath);
        var format = JsonFields.Text(state.ContainsKey("format") ? state["format"] : null);
        if (!AgentText.IsStateFormat(format))
        {
            throw new AgentStandardsException($"{AgentText.StatePath} is in format '{format}'; this version of the agent standards reads {AgentText.StateFormat}.");
        }

        if (!state.ContainsKey("tiers"))
        {
            throw new AgentStandardsException($"{AgentText.StatePath} has no 'tiers'.");
        }

        var tiers = new List<TierRecord>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<JsonNode?> records = state["tiers"] is JsonArray array ? array : [state["tiers"]];
        foreach (var node in records)
        {
            var record = ToRecord(node as JsonObject ?? throw new AgentStandardsException($"{AgentText.StatePath} has a tier that is not an object."), targetRoot);
            if (!keys.Add(record.Key))
            {
                throw new AgentStandardsException($"{AgentText.StatePath} records {record.Key} twice.");
            }

            tiers.Add(record);
        }

        return new SyncedState(tiers);
    }

    private static TierRecord ToRecord(JsonObject record, string targetRoot)
    {
        const string where = AgentText.StatePath;
        foreach (var key in new[] { "source", "tier", "order", "version", "pin", "agentsBlock", "files" })
        {
            if (!record.ContainsKey(key))
            {
                throw new AgentStandardsException($"{where} has no '{key}'.");
            }
        }

        // `blocks`, the hash of each block the tier keeps in another file, is written only when there is one.
        var blocks = record.ContainsKey("blocks") ? record["blocks"] : new JsonObject();
        if (blocks is not JsonObject blockMap)
        {
            throw new AgentStandardsException($"{where}'s blocks must map paths to hashes.");
        }

        if (record["files"] is not JsonObject fileMap)
        {
            throw new AgentStandardsException($"{where}'s files must map paths to hashes.");
        }

        foreach (var path in blockMap.Select(pair => pair.Key).Concat(fileMap.Select(pair => pair.Key)))
        {
            AgentText.CheckoutPath(targetRoot, path);
            if (TierManifest.IsControlFile(path))
            {
                throw new AgentStandardsException($"{where} cannot record {path} as a tier copy.");
            }
        }

        return new TierRecord(
            JsonFields.Text(record["source"]),
            JsonFields.Text(record["tier"]),
            ToInt(record["order"], where),
            JsonFields.Text(record["version"]),
            TierPin.From(record["pin"]),
            JsonFields.Text(record["agentsBlock"]),
            Pairs(blockMap),
            Pairs(fileMap));
    }

    private static List<KeyValuePair<string, string>> Pairs(JsonObject map) =>
        map.Select(pair => new KeyValuePair<string, string>(pair.Key, JsonFields.Text(pair.Value))).ToList();

    // As PowerShell's [int] cast: a number rounds half to even, and a string is parsed.
    private static int ToInt(JsonNode? node, string where)
    {
        if (node is JsonValue value)
        {
            if (value.GetValueKind() == JsonValueKind.Number)
            {
                if (value.TryGetValue<int>(out var whole))
                {
                    return whole;
                }

                if (value.TryGetValue<double>(out var number))
                {
                    return Convert.ToInt32(number);
                }
            }

            if (value.GetValueKind() == JsonValueKind.String && int.TryParse(value.GetValue<string>().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        throw new AgentStandardsException($"{where}'s order '{JsonFields.Text(node)}' is not a whole number.");
    }

    /// <summary>
    /// Writes docs/agents/synced.json with the tiers in order, and each tier's blocks and files
    /// sorted.
    /// </summary>
    public static void Write(string targetRoot, IEnumerable<TierRecord> tiers)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            writer.WriteString("format", AgentText.StateFormat);
            writer.WriteStartArray("tiers");
            foreach (var tier in tiers.OrderBy(tier => tier.Order).ThenBy(tier => tier.Key, NameOrder.Instance))
            {
                writer.WriteStartObject();
                writer.WriteString("source", tier.Source);
                writer.WriteString("tier", tier.Tier);
                writer.WriteNumber("order", tier.Order);
                writer.WriteString("version", tier.Version);
                writer.WritePropertyName("pin");
                tier.Pin.Node.WriteTo(writer);
                writer.WriteString("agentsBlock", tier.AgentsBlock);
                if (tier.Blocks.Count > 0)
                {
                    WriteMap(writer, "blocks", tier.Blocks);
                }

                WriteMap(writer, "files", tier.Files);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        AgentText.Write(AgentText.CheckoutPath(targetRoot, AgentText.StatePath), AgentText.Normalise(Encoding.UTF8.GetString(buffer.ToArray())) + "\n");
    }

    // Sorted as Sort-Object sorted the keys, into an [ordered] dictionary, whose keys ignore case:
    // a later key that differs only in case replaces the earlier one's value.
    private static void WriteMap(Utf8JsonWriter writer, string name, IEnumerable<KeyValuePair<string, string>> map)
    {
        var sorted = new List<KeyValuePair<string, string>>();
        foreach (var (key, value) in map.OrderBy(pair => pair.Key, NameOrder.Instance))
        {
            var index = sorted.FindIndex(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                sorted[index] = new(sorted[index].Key, value);
            }
            else
            {
                sorted.Add(new(key, value));
            }
        }

        writer.WriteStartObject(name);
        foreach (var (key, value) in sorted)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// What a repository chooses, in eng/data/agent-standards.json: the optional parts it asks for from
/// a tier, and the prefix it gives every tier's skills.
/// </summary>
internal sealed partial record TierOptions(IReadOnlyList<string> Guides, IReadOnlyList<string> Skills, IReadOnlyList<string> Files)
{
    /// <summary>
    /// The optional guides (by target path), skills and files (shared files and blocks by target
    /// path, or a folder ending in <c>/</c>) the repository asks for from <paramref name="tier"/>.
    /// All are empty when the file, or its entry for the tier, is absent.
    /// </summary>
    public static TierOptions Read(string targetRoot, string tier)
    {
        var none = new TierOptions([], [], []);
        if (OptionsFile(targetRoot) is not { } options)
        {
            return none;
        }

        if (!options.ContainsKey("tiers") || options["tiers"] is not JsonObject tiers || !tiers.ContainsKey(tier))
        {
            return none;
        }

        if (tiers[tier] is not JsonObject entry)
        {
            throw new AgentStandardsException($"{AgentText.OptionsPath}'s {tier} entry must be an object.");
        }

        foreach (var (key, _) in entry)
        {
            if (key is not ("guides" or "skills" or "files"))
            {
                throw new AgentStandardsException($"{AgentText.OptionsPath}'s {tier} entry has an unknown key '{key}'.");
            }
        }

        return new TierOptions(List(entry, "guides"), List(entry, "skills"), List(entry, "files"));
    }

    /// <summary>The prefix the repository gives every tier's skills, empty for none, or null when it has not chosen.</summary>
    public static string? SkillPrefix(string targetRoot)
    {
        if (OptionsFile(targetRoot) is not { } options || !options.ContainsKey("skillPrefix"))
        {
            return null;
        }

        var prefix = JsonFields.Text(options["skillPrefix"]);
        return prefix.Length == 0 || PrefixPattern().IsMatch(prefix)
            ? prefix
            : throw new AgentStandardsException($"{AgentText.OptionsPath}'s skillPrefix '{prefix}' is not lowercase letters, digits and hyphens that end in a hyphen, such as abc-.");
    }

    private static JsonObject? OptionsFile(string targetRoot)
    {
        var path = AgentText.CheckoutPath(targetRoot, AgentText.OptionsPath);
        if (!File.Exists(path))
        {
            return null;
        }

        var options = JsonFields.ParseObject(AgentText.Read(path), AgentText.OptionsPath);
        foreach (var (key, _) in options)
        {
            if (key is not ("tiers" or "skillPrefix"))
            {
                throw new AgentStandardsException($"{AgentText.OptionsPath} has an unknown key '{key}'.");
            }
        }

        return options;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*-\z")]
    private static partial Regex PrefixPattern();

    // As @($value | ForEach-Object { [string]$_ }): each item of a list, or the lone value, as text.
    private static List<string> List(JsonObject entry, string name)
    {
        if (!entry.ContainsKey(name))
        {
            return [];
        }

        return entry[name] is JsonArray array ? array.Select(JsonFields.Text).ToList() : [JsonFields.Text(entry[name])];
    }
}
