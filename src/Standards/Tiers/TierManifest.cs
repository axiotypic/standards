using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>A part of a tier copied from its source path to a target path in the repository.</summary>
internal sealed record TierPart(string Source, string Target, bool Optional);

/// <summary>A skill of a tier.</summary>
/// <param name="Source">Its name in the tier, which is its folder's.</param>
/// <param name="Name">Its name in a repository: the repository's prefix, then its name in the tier.</param>
internal sealed record TierSkill(string Source, string Name, bool Optional);

/// <summary>How a repository pins a tier: <c>workflows</c>, by its <c>uses:</c> lines, or <c>package</c>, by a PackageVersion.</summary>
/// <param name="Node">The pin as the manifest or synced.json holds it, written back as it is.</param>
internal sealed record TierPin(string Kind, string? Package, JsonNode Node)
{
    public static TierPin Workflows() => new("workflows", null, new JsonObject { ["kind"] = "workflows" });

    /// <summary>A pin read from synced.json, whatever it holds.</summary>
    public static TierPin From(JsonNode? node) => new(
        JsonFields.Text(node is JsonObject pin ? pin["kind"] : null),
        node is JsonObject other && other.ContainsKey("package") ? JsonFields.Text(other["package"]) : null,
        node?.DeepClone() ?? JsonValue.Create((string?)null)!);
}

/// <summary>A tier, as its tier.json describes it, with its guides, skills, files and blocks listed.</summary>
/// <param name="NamesItsSkills">
/// Whether its skills keep the names it gives them in every repository, as those of a tier in the
/// first format do.
/// </param>
/// <param name="SkillPrefix">What <see cref="Named"/> put before each skill's name; empty until then.</param>
internal sealed partial record TierManifest(
    string Root,
    string Source,
    string Tier,
    int Order,
    string Path,
    string BlockPath,
    int MaxBytes,
    string SkillsPath,
    bool NamesItsSkills,
    string SkillPrefix,
    IReadOnlyList<TierPart> Guides,
    IReadOnlyList<TierSkill> Skills,
    IReadOnlyList<TierPart> Files,
    IReadOnlyList<TierPart> Blocks,
    TierPin Pin)
{
    public string Key => AgentText.TierKey(Source, Tier);

    private static readonly string[] Known = ["format", "source", "tier", "order", "path", "block", "guides", "skills", "skillsPath", "files", "blocks", "optional", "pin"];

    /// <summary>
    /// Reads and checks the tier.json in <paramref name="sourceRoot"/>. Every file it names must
    /// exist under the folder.
    /// </summary>
    public static TierManifest Read(string sourceRoot)
    {
        sourceRoot = System.IO.Path.GetFullPath(sourceRoot);
        var path = AgentText.CheckoutPath(sourceRoot, AgentText.ManifestName);
        if (!File.Exists(path))
        {
            throw new AgentStandardsException($"{sourceRoot} has no {AgentText.ManifestName}, so it is not a source of agent standards.");
        }

        var manifest = JsonFields.ParseObject(AgentText.Read(path), path);
        // The format first: another one has other keys, and its name says more than an unknown key does.
        if (!manifest.ContainsKey("format"))
        {
            throw new AgentStandardsException($"{path} has no 'format'.");
        }

        var format = JsonFields.Text(manifest["format"]);
        var first = AgentText.IsFirstManifestFormat(format);
        if (!first && format != AgentText.ManifestFormat)
        {
            throw new AgentStandardsException($"{path} is in format '{format}'; this sync reads {AgentText.ManifestFormat}.");
        }

        foreach (var (name, _) in manifest)
        {
            if (!Known.Contains(name, StringComparer.Ordinal))
            {
                throw new AgentStandardsException($"{path} has an unknown key '{name}'.");
            }
        }

        foreach (var name in new[] { "source", "tier", "order", "block", "pin" })
        {
            if (!manifest.ContainsKey(name))
            {
                throw new AgentStandardsException($"{path} has no '{name}'.");
            }
        }

        var source = JsonFields.Text(manifest["source"]);
        if (!SourcePattern().IsMatch(source))
        {
            throw new AgentStandardsException($"{path}'s source '{source}' is not owner/name.");
        }

        var tier = JsonFields.Text(manifest["tier"]);
        if (!TierPattern().IsMatch(tier))
        {
            throw new AgentStandardsException($"{path}'s tier '{tier}' is not lowercase letters, digits and hyphens.");
        }

        if (JsonFields.WholeNumber(manifest["order"]) is not { } order || order < 0)
        {
            throw new AgentStandardsException($"{path}'s order must be a whole number from 0.");
        }

        var key = AgentText.TierKey(source, tier);
        var folder = manifest.ContainsKey("path") ? JsonFields.Text(manifest["path"]) : string.Empty;
        if (folder.Length > 0)
        {
            AssertRelativePath(folder, $"{path}'s path");
        }

        if (manifest["block"] is not JsonObject block || !block.ContainsKey("path") || !block.ContainsKey("maxBytes"))
        {
            throw new AgentStandardsException($"{path}'s block needs a path and a maxBytes.");
        }

        var blockPath = JsonFields.Text(block["path"]);
        AssertRelativePath(blockPath, $"{path}'s block path");
        if (!File.Exists(AgentText.CheckoutPath(sourceRoot, blockPath)))
        {
            throw new AgentStandardsException($"{key}'s block {blockPath} is missing.");
        }

        if (JsonFields.WholeNumber(block["maxBytes"]) is not { } maxBytes || maxBytes <= 0)
        {
            throw new AgentStandardsException($"{path}'s block maxBytes must be a whole number above 0.");
        }

        var skillsPath = manifest.ContainsKey("skillsPath") ? JsonFields.Text(manifest["skillsPath"]) : "skills";
        AssertRelativePath(skillsPath, $"{path}'s skillsPath");

        var optional = manifest.ContainsKey("optional") ? manifest["optional"] : new JsonObject();
        if (optional is not JsonObject optionalParts)
        {
            throw new AgentStandardsException($"{path}'s optional must be an object.");
        }

        foreach (var (part, _) in optionalParts)
        {
            if (part is not ("guides" or "skills" or "files" or "blocks"))
            {
                throw new AgentStandardsException($"{path}'s optional has an unknown key '{part}'.");
            }
        }

        var guides = new List<TierPart>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (map, isOptional) in new[] { (Part(manifest, "guides"), false), (Part(optionalParts, "guides"), true) })
        {
            if (map is not JsonObject guideMap)
            {
                throw new AgentStandardsException($"{path}'s guides must map source paths to target paths.");
            }

            foreach (var (guide, value) in guideMap)
            {
                var target = JsonFields.Text(value);
                AssertRelativePath(guide, $"{key}'s guide");
                AssertRelativePath(target, $"{key}'s guide target");
                if (!guide.EndsWith(".md", StringComparison.Ordinal) || !target.EndsWith(".md", StringComparison.Ordinal))
                {
                    throw new AgentStandardsException($"{key}'s guide {guide} → {target} is not Markdown.");
                }

                if (!File.Exists(AgentText.CheckoutPath(sourceRoot, guide)))
                {
                    throw new AgentStandardsException($"{key}'s guide {guide} is missing.");
                }

                if (IsControlFile(target) || AgentFolder().IsMatch(target))
                {
                    throw new AgentStandardsException($"{key}'s guide cannot be copied to {target}.");
                }

                if (!targets.Add(target))
                {
                    throw new AgentStandardsException($"{key} copies two guides to {target}.");
                }

                // A repository adds to a guide in docs/agents/guides/<name>, so names must not repeat.
                if (!names.Add(System.IO.Path.GetFileName(target)))
                {
                    throw new AgentStandardsException($"{key} has two guides named {System.IO.Path.GetFileName(target)}.");
                }

                guides.Add(new TierPart(guide, target, isOptional));
            }
        }

        // Shared files: whole copies, and marked blocks in files that take # comments.
        var files = new List<TierPart>();
        var blocks = new List<TierPart>();
        foreach (var (kind, list, map, isOptional) in new[]
        {
            ("file", files, Part(manifest, "files"), false),
            ("file", files, Part(optionalParts, "files"), true),
            ("block", blocks, Part(manifest, "blocks"), false),
            ("block", blocks, Part(optionalParts, "blocks"), true),
        })
        {
            if (map is not JsonObject partMap)
            {
                throw new AgentStandardsException($"{path}'s {kind}s must map source paths to target paths.");
            }

            foreach (var (part, value) in partMap)
            {
                var target = JsonFields.Text(value);
                AssertRelativePath(part, $"{key}'s {kind}");
                AssertRelativePath(target, $"{key}'s {kind} target");
                if (!File.Exists(AgentText.CheckoutPath(sourceRoot, part)))
                {
                    throw new AgentStandardsException($"{key}'s {kind} {part} is missing.");
                }

                if (IsControlFile(target) || AgentFolder().IsMatch(target))
                {
                    throw new AgentStandardsException($"{key}'s {kind} cannot be copied to {target}.");
                }

                if (kind == "block" && AgentText.CommentStyle(target) != "#")
                {
                    throw new AgentStandardsException($"{key}'s block {part} → {target} needs a file that takes # comments, such as .editorconfig.");
                }

                if (!targets.Add(target))
                {
                    throw new AgentStandardsException($"{key} copies two parts to {target}.");
                }

                list.Add(new TierPart(part, target, isOptional));
            }
        }

        var skills = new List<TierSkill>();
        var skillNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (list, isOptional) in new[] { (SkillList(manifest), false), (SkillList(optionalParts), true) })
        {
            foreach (var item in list)
            {
                var name = item is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
                if (name is null || !TierPattern().IsMatch(name))
                {
                    throw new AgentStandardsException($"{key}'s skill '{JsonFields.Text(item)}' is not lowercase letters, digits and hyphens.");
                }

                if (!skillNames.Add(name))
                {
                    throw new AgentStandardsException($"{key} lists skill {name} twice.");
                }

                if (!File.Exists(AgentText.CheckoutPath(sourceRoot, $"{skillsPath}/{name}/SKILL.md")))
                {
                    throw new AgentStandardsException($"{key}'s skill {name} has no {skillsPath}/{name}/SKILL.md.");
                }

                skills.Add(new TierSkill(name, name, isOptional));
            }
        }

        if (manifest["pin"] is not JsonObject pin || !pin.ContainsKey("kind"))
        {
            throw new AgentStandardsException($"{path}'s pin needs a kind.");
        }

        var pinKind = JsonFields.Text(pin["kind"]);
        string? package = null;
        switch (pinKind)
        {
            case "workflows":
                if (pin.Count != 1)
                {
                    throw new AgentStandardsException($"{path}'s workflows pin takes no other keys.");
                }

                break;
            case "package":
                package = pin.ContainsKey("package") ? JsonFields.Text(pin["package"]) : null;
                if (pin.Count != 2 || package is null || !PackagePattern().IsMatch(package))
                {
                    throw new AgentStandardsException($"{path}'s package pin needs the package's id, and nothing else.");
                }

                break;
            default:
                throw new AgentStandardsException($"{path}'s pin kind '{pinKind}' is not workflows or package.");
        }

        return new TierManifest(
            sourceRoot,
            source,
            tier,
            (int)order,
            folder,
            blockPath,
            (int)maxBytes,
            skillsPath,
            first,
            string.Empty,
            guides,
            skills,
            files,
            blocks,
            new TierPin(pinKind, package, pin.DeepClone()));
    }

    /// <summary>
    /// The tier with its skills named as a repository knows them: <paramref name="prefix"/>, which
    /// the repository chooses, then the name in the tier. Throws when the repository has chosen none
    /// and the tier needs it.
    /// </summary>
    public TierManifest Named(string? prefix)
    {
        if (NamesItsSkills || Skills.Count == 0)
        {
            return this;
        }

        // Nothing else tells a sync that the prefix was forgotten, so "" says that there is none.
        return prefix is null
            ? throw new AgentStandardsException($"{AgentText.OptionsPath} has no skillPrefix, which goes before the name of each skill {Key} copies. Set it to the organisation's, such as abc-, or to \"\" for none.")
            : this with { SkillPrefix = prefix, Skills = [.. Skills.Select(skill => skill with { Name = prefix + skill.Source })] };
    }

    /// <summary>
    /// Throws unless <paramref name="version"/> is a version of the tier: a vX.Y.Z release for a
    /// workflows pin, or a NuGet version for a package pin.
    /// </summary>
    public void AssertVersion(string version)
    {
        if (Pin.Kind == "workflows")
        {
            if (!ReleasePattern().IsMatch(version))
            {
                throw new AgentStandardsException($"'{version}' is not a {Source} release such as v1.0.0.");
            }
        }
        else if (!PackageVersionPattern().IsMatch(version))
        {
            throw new AgentStandardsException($"'{version}' is not a version of {Pin.Package} such as 2026.183.4.");
        }
    }

    private static JsonNode? Part(JsonObject parent, string name) => parent.ContainsKey(name) ? parent[name] : new JsonObject();

    private static JsonArray SkillList(JsonObject parent)
    {
        if (!parent.ContainsKey("skills"))
        {
            return [];
        }

        // As PowerShell's @(...): a lone value is a list of one.
        return parent["skills"] is JsonArray array ? array : new JsonArray(parent["skills"]?.DeepClone());
    }

    internal static bool IsControlFile(string path) =>
        path.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase)
        || path.Equals(AgentText.StatePath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(AgentText.OptionsPath, StringComparison.OrdinalIgnoreCase);

    private static void AssertRelativePath(string path, string what)
    {
        if (!AgentText.IsRelativePath(path))
        {
            throw new AgentStandardsException($"{what} '{path}' is not a relative path with forward slashes.");
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    internal static partial Regex SourcePattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*$")]
    internal static partial Regex TierPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+$", RegexOptions.IgnoreCase)]
    private static partial Regex PackagePattern();

    [GeneratedRegex(@"^\.(agents|claude)/", RegexOptions.IgnoreCase)]
    private static partial Regex AgentFolder();

    [GeneratedRegex(@"^v\d+\.\d+\.\d+$")]
    internal static partial Regex ReleasePattern();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$")]
    private static partial Regex PackageVersionPattern();
}

/// <summary>Reads JSON as PowerShell's ConvertFrom-Json -AsHashtable did, leniently.</summary>
internal static class JsonFields
{
    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The JSON in <paramref name="text"/>, which must be an object. <paramref name="path"/> names it in a message.</summary>
    public static JsonObject ParseObject(string text, string path)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: Options);
        }
        catch (JsonException exception)
        {
            throw new AgentStandardsException($"{path} is not valid JSON: {exception.Message}", exception);
        }

        return node as JsonObject ?? throw new AgentStandardsException($"{path} is not a JSON object.");
    }

    /// <summary>A value as PowerShell's [string] cast gives it: a string as it is, null as empty, anything else as its JSON.</summary>
    public static string Text(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        JsonValue value when value.GetValueKind() == JsonValueKind.True => "True",
        JsonValue value when value.GetValueKind() == JsonValueKind.False => "False",
        _ => node.ToJsonString(),
    };

    /// <summary>A whole number, as PowerShell read a JSON integer into an Int64; null for anything else.</summary>
    public static long? WholeNumber(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<long>(out var number) ? number : null;
}
