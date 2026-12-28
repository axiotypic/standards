using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>A tier's block in AGENTS.md, or in a file that takes <c>#</c> comments, such as .editorconfig.</summary>
/// <param name="Source">The tier's source repository, such as <c>axiotypic/standards</c>.</param>
/// <param name="Tier">The tier's id, such as <c>shared</c>.</param>
/// <param name="Version">The version its AGENTS.md marker names; empty in a file block, whose markers carry none.</param>
/// <param name="Start">Where the block, with its markers, starts in the normalised text.</param>
/// <param name="End">Where the block, with its markers, ends in the normalised text.</param>
/// <param name="Text">The text between the markers, without the line breaks around it.</param>
internal sealed record AgentBlock(string Source, string Tier, string Version, int Start, int End, string Text)
{
    public string Key => AgentText.TierKey(Source, Tier);
}

/// <summary>
/// Reads and writes the tiers' marked blocks: in AGENTS.md, between
/// <c>&lt;!-- BEGIN &lt;source&gt; agents:&lt;tier&gt; &lt;version&gt; --&gt;</c> and
/// <c>&lt;!-- END &lt;source&gt; agents:&lt;tier&gt; --&gt;</c>, and in a shared file, between
/// <c># BEGIN &lt;source&gt; agents:&lt;tier&gt;</c> and <c># END &lt;source&gt; agents:&lt;tier&gt;</c> lines.
/// </summary>
internal static partial class AgentBlocks
{
    /// <summary>Each tier's block in AGENTS.md, in the order they appear. Throws when the markers do not pair up.</summary>
    public static IReadOnlyList<AgentBlock> AgentsBlocks(string agentsText)
    {
        var text = AgentText.Normalise(agentsText);
        var blocks = new List<AgentBlock>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        foreach (Match begin in BeginPattern().Matches(text))
        {
            var source = begin.Groups["source"].Value;
            if (!begin.Groups["tier"].Success)
            {
                throw new AgentStandardsException($"AGENTS.md has a BEGIN {source} agents marker that names no tier.");
            }

            var tier = begin.Groups["tier"].Value;
            var key = AgentText.TierKey(source, tier);
            if (begin.Index < position)
            {
                throw new AgentStandardsException($"AGENTS.md's {key} block starts inside another block.");
            }

            if (!seen.Add(key))
            {
                throw new AgentStandardsException($"AGENTS.md has more than one {key} block.");
            }

            var endMarker = $"<!-- END {key} -->";
            var start = begin.Index + begin.Length;
            var end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
            if (end < 0)
            {
                throw new AgentStandardsException($"AGENTS.md has a BEGIN {key} marker but no '{endMarker}'.");
            }

            blocks.Add(new AgentBlock(
                source,
                tier,
                begin.Groups["version"].Value.TrimEnd('.'),
                begin.Index,
                end + endMarker.Length,
                text[start..end].Trim('\n')));
            position = end + endMarker.Length;
        }

        if (EndPattern().Count(text) != blocks.Count)
        {
            throw new AgentStandardsException("AGENTS.md has an END agents marker that closes no block.");
        }

        return blocks;
    }

    /// <summary>
    /// AGENTS.md's text with a tier's block replaced, or inserted when <paramref name="insert"/> is
    /// set and the tier has no block yet: before the first block of a tier with a higher order,
    /// otherwise after the last block, or after the first level-one heading when there are none.
    /// <paramref name="orders"/> gives the other tiers' orders by key; a block whose order is not
    /// known counts as earlier.
    /// </summary>
    public static string SetAgentsBlock(
        string agentsText,
        string block,
        string source,
        string tier,
        string version,
        int order,
        IReadOnlyDictionary<string, int> orders,
        bool insert)
    {
        var text = AgentText.Normalise(agentsText);
        var key = AgentText.TierKey(source, tier);
        var section = $"<!-- BEGIN {key} {version} -->\n{AgentText.Normalise(block).Trim('\n')}\n<!-- END {key} -->";
        var blocks = AgentsBlocks(text);

        if (blocks.FirstOrDefault(found => found.Key == key) is { } existing)
        {
            return text[..existing.Start] + section + text[existing.End..];
        }

        if (!insert)
        {
            throw new AgentStandardsException($"AGENTS.md has no {key} block. Adopt the tier with --insert-block first.");
        }

        if (blocks.FirstOrDefault(found => orders.TryGetValue(found.Key, out var other) && other > order) is { } later)
        {
            return JoinAgentsSection(text[..later.Start], section, text[later.Start..]);
        }

        if (blocks.Count > 0)
        {
            var last = blocks[^1];
            return JoinAgentsSection(text[..last.End], section, text[last.End..]);
        }

        var heading = Heading().Match(text);
        if (!heading.Success)
        {
            return JoinAgentsSection(string.Empty, section, text);
        }

        var after = heading.Index + heading.Length;
        return JoinAgentsSection(text[..after], section, text[after..]);
    }

    /// <summary>
    /// AGENTS.md's text with the block of <paramref name="key"/> marked as that of
    /// <paramref name="other"/>, where it is, or unchanged when it has none.
    /// </summary>
    public static string RenameAgentsBlock(string agentsText, string key, string other)
    {
        var text = AgentText.Normalise(agentsText);
        return AgentsBlocks(text).FirstOrDefault(found => found.Key == key) is { } block
            ? $"{text[..block.Start]}<!-- BEGIN {other} {block.Version} -->\n{block.Text}\n<!-- END {other} -->{text[block.End..]}"
            : text;
    }

    private static string JoinAgentsSection(string before, string section, string after)
    {
        var head = before.TrimEnd('\n');
        var prefix = head.Length > 0 ? $"{head}\n\n" : string.Empty;
        return $"{prefix}{section}\n\n{after.TrimStart('\n')}";
    }

    /// <summary>
    /// Each tier's block in a file that takes <c>#</c> comments, in order. <paramref name="path"/>
    /// names the file in messages. Throws when the markers do not pair up.
    /// </summary>
    public static IReadOnlyList<AgentBlock> FileBlocks(string fileText, string path)
    {
        var text = AgentText.Normalise(fileText);
        var blocks = new List<AgentBlock>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        foreach (Match begin in FileBeginPattern().Matches(text))
        {
            var key = AgentText.TierKey(begin.Groups["source"].Value, begin.Groups["tier"].Value);
            if (begin.Index < position)
            {
                throw new AgentStandardsException($"{path}'s {key} block starts inside another block.");
            }

            if (!seen.Add(key))
            {
                throw new AgentStandardsException($"{path} has more than one {key} block.");
            }

            var start = begin.Index + begin.Length;
            var end = new Regex($@"(?m)^# END {Regex.Escape(key)}[ \t]*$", RegexOptions.None, TimeSpan.FromSeconds(10)).Match(text, start);
            if (!end.Success)
            {
                throw new AgentStandardsException($"{path} has a BEGIN {key} marker but no '# END {key}' line.");
            }

            blocks.Add(new AgentBlock(
                begin.Groups["source"].Value,
                begin.Groups["tier"].Value,
                string.Empty,
                begin.Index,
                end.Index + end.Length,
                text[start..end.Index].Trim('\n')));
            position = end.Index + end.Length;
        }

        if (FileEndPattern().Count(text) != blocks.Count)
        {
            throw new AgentStandardsException($"{path} has an END agents marker that closes no block.");
        }

        return blocks;
    }

    /// <summary>
    /// A file's text with a tier's block replaced, or inserted when <paramref name="insert"/> is set
    /// and the file has no block of the tier yet: before the first block of a tier with a higher
    /// order, otherwise after the last block, or at the top of the file when it has none. The BEGIN
    /// marker names the block's source file, <paramref name="from"/>.
    /// </summary>
    public static string SetFileBlock(
        string fileText,
        string path,
        string block,
        string source,
        string tier,
        string from,
        int order,
        IReadOnlyDictionary<string, int> orders,
        bool insert)
    {
        var text = AgentText.Normalise(fileText);
        var key = AgentText.TierKey(source, tier);
        var body = AgentText.Normalise(block).Trim('\n');
        // A marker line inside the block would pair with the wrong BEGIN or END.
        if (FileBeginPattern().IsMatch(body) || FileEndPattern().IsMatch(body))
        {
            throw new AgentStandardsException($"The {key} block for {path}, from {from}, holds a '# BEGIN' or '# END' agents marker line of its own.");
        }

        var note = $"Copied from {source} {from}. Change it there; the check-agent-standards action fails on local edits. Put this repository's own settings after the END line.";
        var section = $"# BEGIN {key}. {note}\n{body}\n# END {key}";
        var blocks = FileBlocks(text, path);

        string result;
        if (blocks.FirstOrDefault(found => found.Key == key) is { } existing)
        {
            result = text[..existing.Start] + section + text[existing.End..];
        }
        else if (!insert)
        {
            throw new AgentStandardsException($"{path} has no {key} block. Add it with --insert-block, in a pull request that removes the settings it now supplies.");
        }
        else if (blocks.FirstOrDefault(found => orders.TryGetValue(found.Key, out var other) && other > order) is { } later)
        {
            result = JoinFileSection(text[..later.Start], section, text[later.Start..]);
        }
        else if (blocks.Count > 0)
        {
            result = JoinFileSection(text[..blocks[^1].End], section, text[blocks[^1].End..]);
        }
        else
        {
            result = JoinFileSection(string.Empty, section, text);
        }

        // The result must read back as the block written, so a sync refuses before it writes anything.
        if (FileBlocks(result, path).FirstOrDefault(found => found.Key == key) is not { } written || written.Text != body)
        {
            throw new AgentStandardsException($"The {key} block for {path}, from {from}, does not read back as written.");
        }

        return result;
    }

    /// <summary>
    /// A file's text with the block of <paramref name="key"/> marked as that of
    /// <paramref name="other"/>, where it is, or unchanged when it has none.
    /// </summary>
    public static string RenameFileBlock(string fileText, string path, string key, string other)
    {
        var text = AgentText.Normalise(fileText);
        return FileBlocks(text, path).FirstOrDefault(found => found.Key == key) is { } block
            ? $"{text[..block.Start]}# BEGIN {other}\n{block.Text}\n# END {other}{text[block.End..]}"
            : text;
    }

    private static string JoinFileSection(string before, string section, string after)
    {
        var head = before.TrimEnd('\n');
        var tail = after.TrimStart('\n');
        var prefix = head.Length > 0 ? $"{head}\n\n" : string.Empty;
        return tail.Length > 0 ? $"{prefix}{section}\n\n{tail}" : $"{prefix}{section}\n";
    }

    /// <summary>A file's text without a tier's block, or the text unchanged when it has none.</summary>
    public static string RemoveFileBlock(string fileText, string path, string key)
    {
        var text = AgentText.Normalise(fileText);
        if (FileBlocks(text, path).FirstOrDefault(found => found.Key == key) is not { } block)
        {
            return text;
        }

        var before = text[..block.Start].TrimEnd('\n');
        var after = text[block.End..].TrimStart('\n');
        if (before.Length > 0 && after.Length > 0)
        {
            return $"{before}\n\n{after}";
        }

        return before.Length > 0 ? $"{before}\n" : after;
    }

    // `<!-- BEGIN <source> agents:<tier> <version> -->`. A marker that names no tier is matched too, to be refused.
    [GeneratedRegex(@"<!-- BEGIN (?<source>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+) agents(?::(?<tier>[a-z0-9][a-z0-9-]*))? (?<version>\S+)[^\n]*?-->")]
    private static partial Regex BeginPattern();

    [GeneratedRegex(@"<!-- END [A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+ agents(?::[a-z0-9][a-z0-9-]*)? -->")]
    private static partial Regex EndPattern();

    // The markers in a file carry no version, so the file changes only when the block does.
    [GeneratedRegex(@"(?m)^# BEGIN (?<source>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+) agents:(?<tier>[a-z0-9][a-z0-9-]*)(?![a-z0-9-])[^\n]*$")]
    private static partial Regex FileBeginPattern();

    [GeneratedRegex(@"(?m)^# END [A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+ agents:[a-z0-9][a-z0-9-]*[ \t]*$")]
    private static partial Regex FileEndPattern();

    [GeneratedRegex(@"(?m)^# .*$")]
    private static partial Regex Heading();
}
