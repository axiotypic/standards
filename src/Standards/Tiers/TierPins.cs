using System.Text.RegularExpressions;
using System.Xml;

namespace Standards.Tiers;

/// <summary>The version of a tier a repository pins, or null when it pins none, and words that name the pin or say what is missing.</summary>
internal sealed record PinnedVersion(string? Version, string Description);

/// <summary>Reads, from a repository's own files, the version of a tier it pins, and raises its pins of a source repository.</summary>
internal static partial class TierPins
{
    /// <summary>
    /// The version of a tier <paramref name="targetRoot"/> pins.
    /// <list type="bullet">
    /// <item><c>workflows</c>: the highest vX.Y.Z release in the comment of a <c>uses: &lt;source&gt;/&lt;path&gt;@&lt;commit&gt;</c>
    /// line in a YAML file under .github. A sync raises every such pin to one release.</item>
    /// <item><c>package</c>: the package's PackageVersion in Directory.Packages.props, with a
    /// property such as <c>$(AcmeCoreVersion)</c> resolved from the same file.</item>
    /// </list>
    /// </summary>
    public static PinnedVersion Read(string targetRoot, string source, TierPin pin) => pin.Kind switch
    {
        "workflows" => Workflows(targetRoot, source),
        "package" => Package(targetRoot, pin.Package ?? string.Empty),
        _ => throw new AgentStandardsException($"{AgentText.TierKey(source, "?")} has an unknown pin kind '{pin.Kind}'."),
    };

    internal static string PinPath(string targetRoot, string kind) =>
        AgentText.CheckoutPath(targetRoot, kind == "workflows" ? ".github" : "Directory.Packages.props");

    /// <summary>The YAML files under .github, as Get-ChildItem listed them: hidden ones left out, in path order.</summary>
    public static IReadOnlyList<string> WorkflowFiles(string targetRoot)
    {
        var github = PinPath(targetRoot, "workflows");
        return Directory.Exists(github)
            ? AgentText.VisibleFiles(github).Where(file => Path.GetExtension(file).ToLowerInvariant() is ".yml" or ".yaml").ToList()
            : [];
    }

    private static PinnedVersion Workflows(string targetRoot, string source)
    {
        var pattern = new Regex($@"(?m)^[ \t]*(?:-[ \t]+)?uses:[ \t]*{Regex.Escape(source)}/[^@\s]+@{CommitId.Pattern}[ \t]*#[ \t]*(?<tag>v\d+\.\d+\.\d+)[ \t]*$", RegexOptions.None, TimeSpan.FromSeconds(10));
        var found = new List<(string Tag, Version Version, string Where)>();
        foreach (var file in WorkflowFiles(targetRoot))
        {
            var text = AgentText.Normalise(AgentText.Read(file));
            var relative = AgentText.Relative(targetRoot, file);
            foreach (Match match in pattern.Matches(text))
            {
                var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                var tag = match.Groups["tag"].Value;
                found.Add((tag, Version.Parse(tag[1..]), $"{relative}:{line}"));
            }
        }

        if (found.Count == 0)
        {
            return new PinnedVersion(null, $"no `uses: {source}/<path>@<commit> # vX.Y.Z` line under .github");
        }

        var highest = found.OrderByDescending(pin => pin.Version).First();
        var at = found.Where(pin => pin.Tag == highest.Tag).ToList();
        var tags = found.OrderBy(pin => pin.Version).DistinctBy(pin => pin.Version).Select(pin => pin.Tag).ToList();
        var description = $"{source} {highest.Tag}, on {at[0].Where}";
        if (at.Count > 1)
        {
            description += $" and {at.Count - 1} more";
        }

        if (tags.Count > 1)
        {
            description += $", the highest of {string.Join(", ", tags)}";
        }

        return new PinnedVersion(highest.Tag, description);
    }

    private static PinnedVersion Package(string targetRoot, string package)
    {
        var path = PinPath(targetRoot, "package");
        if (!File.Exists(path))
        {
            return new PinnedVersion(null, $"no Directory.Packages.props, so no PackageVersion for {package}");
        }

        var xml = new XmlDocument { XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(new StringReader(AgentText.Read(path)), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            xml.Load(reader);
        }
        catch (XmlException exception)
        {
            return new PinnedVersion(null, $"Directory.Packages.props, which is not valid XML: {exception.Message}");
        }

        // MSBuild property names ignore case. A later unconditional definition wins, as in an evaluation.
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (XmlNode node in xml.SelectNodes("/*[local-name()='Project']/*[local-name()='PropertyGroup' and not(@Condition)]/*[not(@Condition)]")!)
        {
            properties[node.LocalName] = node.InnerText.Trim();
        }

        var items = xml.SelectNodes("//*[local-name()='PackageVersion']")!.OfType<XmlElement>()
            .Where(item => string.Equals(item.GetAttribute("Include"), package, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (items.Count == 0)
        {
            return new PinnedVersion(null, $"no PackageVersion for {package} in Directory.Packages.props");
        }

        if (items.Count > 1)
        {
            return new PinnedVersion(null, $"{items.Count} PackageVersion items for {package} in Directory.Packages.props");
        }

        var declared = items[0].GetAttribute("Version");
        var version = declared;
        for (var depth = 0; PropertyReference().Match(version) is { Success: true } reference; depth++)
        {
            var name = reference.Groups["name"].Value;
            if (!properties.TryGetValue(name, out var value))
            {
                return new PinnedVersion(null, $"a PackageVersion for {package} in Directory.Packages.props whose $({name}) the file does not define");
            }

            if (depth >= 10)
            {
                return new PinnedVersion(null, $"a PackageVersion for {package} in Directory.Packages.props whose properties do not resolve");
            }

            version = version.Replace($"$({name})", value, StringComparison.Ordinal);
        }

        if (version.Length == 0)
        {
            return new PinnedVersion(null, $"a PackageVersion for {package} in Directory.Packages.props with no version");
        }

        var description = $"{package} {version} in Directory.Packages.props";
        if (declared != version)
        {
            description += $" (Version=\"{declared}\")";
        }

        return new PinnedVersion(version, description);
    }

    /// <summary>
    /// Moves every <c>uses: &lt;source&gt;/&lt;path&gt;@&lt;commit&gt; # vX.Y.Z</c> line in the YAML files under
    /// .github to <paramref name="commit"/> and <paramref name="version"/>, and returns the files it
    /// changed, relative to <paramref name="targetRoot"/>. Only the commit and its label change on
    /// each line, so its spacing and line endings stay.
    /// </summary>
    public static IReadOnlyList<string> Raise(string targetRoot, string source, string version, string commit)
    {
        if (!LooseRelease().IsMatch(version))
        {
            throw new AgentStandardsException($"'{version}' is not a release such as v1.2.3.");
        }

        if (!CommitId.IsFull(commit))
        {
            throw new AgentStandardsException($"'{commit}' is not a full commit ID, of 40 or 64 lowercase characters.");
        }

        var pattern = new Regex($@"(?m)^(?<prefix>[ \t]*(?:-[ \t]+)?uses:[ \t]*{Regex.Escape(source)}/[^@\s]+@){CommitId.Pattern}(?<between>[ \t]*#[ \t]*)v\d+\.\d+\.\d+(?<rest>[ \t]*\r?)$", RegexOptions.None, TimeSpan.FromSeconds(10));
        var changed = new List<string>();
        foreach (var file in WorkflowFiles(targetRoot))
        {
            var text = AgentText.Read(file);
            var raised = pattern.Replace(text, match => $"{match.Groups["prefix"].Value}{commit}{match.Groups["between"].Value}{version}{match.Groups["rest"].Value}");
            if (raised != text)
            {
                AgentText.Write(file, raised);
                changed.Add(AgentText.Relative(targetRoot, file));
            }
        }

        return changed;
    }

    [GeneratedRegex(@"\$\((?<name>[A-Za-z_][A-Za-z0-9_.-]*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex PropertyReference();

    [GeneratedRegex(@"^v\d+\.\d+\.\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex LooseRelease();
}
