using System.Text;
using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>What to copy: one tier, from its source folder, into a repository checkout.</summary>
/// <param name="SourceRoot">
/// The tier's source folder, holding tier.json: such as standards/shared in a checkout
/// of this repository, or a downloaded package laid out the same way.
/// </param>
/// <param name="TargetRoot">The root of the repository checkout to update.</param>
/// <param name="Version">
/// The version of the tier being copied: a release of its source such as v1.0.0, or for a tier
/// pinned as a package, its version such as 2026.183.4.
/// </param>
/// <param name="Skills">The skills to copy. Empty copies the tier's skills, with the optional ones the repository asks for.</param>
/// <param name="InsertBlock">
/// Insert the tier's block when AGENTS.md has none yet, or a block it keeps in another file, such as
/// .editorconfig, when that file has none. Used once, when a repository adopts the tier or takes
/// that block.
/// </param>
/// <param name="Replaces">
/// The source, as owner/name, that the repository's copies of this tier came from before the tier
/// moved, or empty. The sync takes over what that source's tier of the same name copied.
/// </param>
internal sealed record TierSyncRequest(string SourceRoot, string TargetRoot, string Version, IReadOnlyList<string> Skills, bool InsertBlock, string Replaces = "");

/// <summary>
/// Copies one tier of agent standards into a repository checkout: what
/// <c>standards sync</c> runs.
/// </summary>
/// <remarks>
/// It writes the tier's block in AGENTS.md, its guides, its skills in both .agents/skills (Codex)
/// and .claude/skills (Claude Code), its shared files, whole, and its blocks in shared files such
/// as .editorconfig, and records them in docs/agents/synced.json with the hash of everything it
/// wrote. The tier's optional parts are copied only when eng/data/agent-standards.json asks for
/// them. What this tier's previous sync wrote and this one does not is deleted. Other tiers' copies
/// and the repository's own sections, settings, guides and skills are not touched. A skill is
/// copied under the repository's skillPrefix and its name, and every mention of it in the copies follows
/// (<see cref="SkillNames"/>). Everything is worked out before anything is written, so a refusal
/// changes nothing.
/// </remarks>
internal static partial class TierSync
{
    private static readonly string[] SkillFolders = [".agents/skills", ".claude/skills"];

    /// <summary>Copies the tier, writing what it did to <paramref name="log"/>. Throws an <see cref="AgentStandardsException"/> when it refuses.</summary>
    public static void Run(TierSyncRequest request, TextWriter log)
    {
        var sourceRoot = Path.GetFullPath(request.SourceRoot);
        var targetRoot = Path.GetFullPath(request.TargetRoot);
        var version = request.Version;
        var tier = TierManifest.Read(sourceRoot).Named(TierOptions.SkillPrefix(targetRoot));
        tier.AssertVersion(version);
        if (request.Replaces.Length > 0 && !TierManifest.SourcePattern().IsMatch(request.Replaces))
        {
            throw new AgentStandardsException($"The source to replace, '{request.Replaces}', is not owner/name.");
        }

        if (string.Equals(request.Replaces, tier.Source, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentStandardsException($"{tier.Key} cannot replace itself: {request.Replaces} is its own source.");
        }

        string SourcePath(string path) => tier.Path.Length > 0 ? $"{tier.Path}/{path}" : path;
        string SyncedNote(string path) => $"<!-- Copied from {tier.Source} {SourcePath(path)} at {version}. Change it there; the check-agent-standards action fails on local edits.";

        var agentsPath = AgentText.CheckoutPath(targetRoot, "AGENTS.md");
        if (!File.Exists(agentsPath))
        {
            throw new AgentStandardsException($"{targetRoot} has no AGENTS.md.");
        }

        // A tier may change its pin. Check the location now and read its value after copying.
        TierPins.PinPath(targetRoot, tier.Pin.Kind);
        var state = SyncedState.Read(targetRoot);
        var records = state?.Tiers.ToList() ?? [];
        var previous = records.FirstOrDefault(record => record.Key == tier.Key);
        var replaced = request.Replaces.Length == 0 ? null
            : records.FirstOrDefault(record => record.Tier == tier.Tier && string.Equals(record.Source, request.Replaces, StringComparison.OrdinalIgnoreCase));
        if (previous is not null && replaced is not null)
        {
            throw new AgentStandardsException($"{AgentText.StatePath} records both {tier.Key} and {replaced.Key}, so one cannot take the other's place.");
        }

        // The tier's own copies, under the source that wrote them: this one, or the one it replaces.
        previous ??= replaced;

        // Files other tiers copied, which this one must not overwrite, files they keep blocks in,
        // which this one must not copy whole, and their place in AGENTS.md and in those files.
        var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var blockFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var orders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.Where(record => !ReferenceEquals(record, previous)))
        {
            orders[record.Key] = record.Order;
            foreach (var (path, _) in record.Files)
            {
                owned[path] = record.Key;
            }

            foreach (var (path, _) in record.Blocks)
            {
                blockFiles[path] = record.Key;
            }
        }

        // What to copy: the tier's own parts, and the optional ones the repository asks for.
        var wanted = TierOptions.Read(targetRoot, tier.Tier);
        var optionalGuides = tier.Guides.Where(guide => guide.Optional).Select(guide => guide.Target).ToList();
        var optionalSkills = tier.Skills.Where(skill => skill.Optional).Select(skill => skill.Name).ToList();
        var optionalFiles = tier.Files.Concat(tier.Blocks).Where(part => part.Optional).Select(part => part.Target).OrderBy(target => target, NameOrder.Instance).ToList();
        foreach (var guide in wanted.Guides.Where(guide => !optionalGuides.Contains(guide, StringComparer.OrdinalIgnoreCase)))
        {
            throw new AgentStandardsException($"{AgentText.OptionsPath} asks for {guide}, which is not an optional guide of {tier.Key}. Optional guides: {List(optionalGuides)}.");
        }

        foreach (var skill in wanted.Skills.Where(skill => !optionalSkills.Contains(skill, StringComparer.OrdinalIgnoreCase)))
        {
            throw new AgentStandardsException($"{AgentText.OptionsPath} asks for skill {skill}, which is not an optional skill of {tier.Key}. Optional skills: {List(optionalSkills)}.");
        }

        // A file is asked for by its target path, or by a folder, ending in /, that holds optional files.
        static bool Names(string entry, string target) => entry == target || (entry.EndsWith('/') && target.StartsWith(entry, StringComparison.Ordinal));
        bool FileWanted(string target) => wanted.Files.Any(entry => Names(entry, target));
        foreach (var entry in wanted.Files.Where(entry => !optionalFiles.Any(target => Names(entry, target))))
        {
            throw new AgentStandardsException($"{AgentText.OptionsPath} asks for file {entry}, which is not an optional file or block of {tier.Key}, nor a folder holding one. Optional files: {List(optionalFiles)}.");
        }

        var available = tier.Skills.Select(skill => skill.Name).OrderBy(name => name, NameOrder.Instance).ToList();
        var skills = request.Skills.Count > 0
            ? request.Skills.Select(name => available.Find(skill => string.Equals(name, skill, StringComparison.OrdinalIgnoreCase))
                ?? throw new AgentStandardsException($"Unknown skill '{name}'. Available: {string.Join(", ", available)}.")).ToList()
            : tier.Skills.Where(skill => !skill.Optional || wanted.Skills.Contains(skill.Name, StringComparer.OrdinalIgnoreCase)).Select(skill => skill.Name).ToList();

        var renames = new SkillNames(tier);

        // Each copy's text by its target path, in the order it is written. Keys ignore case.
        var copies = new OrderedText();

        // The guides. Each one's note points to where the repository adds to it.
        foreach (var guide in tier.Guides.OrderBy(guide => guide.Target, NameOrder.Instance))
        {
            if (guide.Optional && !wanted.Guides.Contains(guide.Target, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var local = $"docs/agents/guides/{Path.GetFileName(guide.Target)}";
            var note = $"{SyncedNote(guide.Source)} If {local} exists, read it too: it adds to this guide and wins where it is more specific. -->";
            copies[guide.Target] = $"{note}\n\n{renames.Apply(AgentText.Read(Path.Combine(sourceRoot, guide.Source)))}";
        }

        // The skills, in both folders the tools read.
        foreach (var skill in skills.OrderBy(skill => skill, NameOrder.Instance))
        {
            var source = tier.Skills.First(entry => entry.Name == skill).Source;
            var skillRoot = AgentText.CheckoutPath(sourceRoot, $"{tier.SkillsPath}/{source}");
            foreach (var folder in SkillFolders)
            {
                AgentText.CheckoutPath(targetRoot, $"{folder}/{skill}");
            }

            foreach (var file in AgentText.VisibleFiles(skillRoot))
            {
                var relative = AgentText.Relative(skillRoot, file);
                var text = AgentText.Read(file);
                if (relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                {
                    text = renames.Apply(text);
                }

                if (string.Equals(relative, "SKILL.md", StringComparison.OrdinalIgnoreCase))
                {
                    // The front matter must stay first, so the note goes after it.
                    var normalised = AgentText.Normalise(text);
                    var front = FrontMatter().Match(normalised);
                    if (!front.Success)
                    {
                        throw new AgentStandardsException($"{tier.SkillsPath}/{source}/SKILL.md has no front matter.");
                    }

                    text = renames.Name(front.Value, source) + "\n" + SyncedNote($"{tier.SkillsPath}/{source}/SKILL.md") + " -->\n" + normalised[front.Length..];
                }

                foreach (var folder in SkillFolders)
                {
                    copies[$"{folder}/{skill}/{relative}"] = text;
                }
            }
        }

        // The shared files, whole. One that takes no comment is copied byte for byte, keeping its
        // encoding, such as the UTF-16 of a Visual Studio spelling exclusion file; the hash compares its text.
        var verbatim = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in tier.Files.OrderBy(file => file.Target, NameOrder.Instance))
        {
            if (file.Optional && !FileWanted(file.Target))
            {
                continue;
            }

            copies[file.Target] = SharedFileText(file);
            if (AgentText.CommentStyle(file.Target) is null)
            {
                verbatim[file.Target] = Path.Combine(sourceRoot, file.Source);
            }
        }

        // The blocks this tier keeps in shared files such as .editorconfig.
        var fileBlocks = tier.Blocks.Where(block => !block.Optional || FileWanted(block.Target)).OrderBy(block => block.Target, NameOrder.Instance).ToList();

        foreach (var path in copies.Keys)
        {
            AgentText.CheckoutPath(targetRoot, path);
            if (owned.TryGetValue(path, out var owner))
            {
                throw new AgentStandardsException($"{tier.Key} would overwrite {path}, which {owner} copied.");
            }

            if (blockFiles.TryGetValue(path, out var holder))
            {
                throw new AgentStandardsException($"{tier.Key} would overwrite {path}, which holds a {holder} block.");
            }
        }

        foreach (var fileBlock in fileBlocks)
        {
            if (owned.TryGetValue(fileBlock.Target, out var owner))
            {
                throw new AgentStandardsException($"{tier.Key} would put a block in {fileBlock.Target}, which {owner} copied whole.");
            }
        }

        // The tier's block in AGENTS.md.
        var block = renames.Apply(AgentText.Normalise(AgentText.Read(Path.Combine(sourceRoot, tier.BlockPath))));
        var bytes = Encoding.UTF8.GetByteCount(block.Trim('\n'));
        if (bytes > tier.MaxBytes)
        {
            throw new AgentStandardsException($"The {tier.Key} block is {bytes} bytes, over its limit of {tier.MaxBytes}; move detail into a guide or skill.");
        }

        var agentsBefore = AgentText.Read(agentsPath);
        if (replaced is not null)
        {
            agentsBefore = AgentBlocks.RenameAgentsBlock(agentsBefore, replaced.Key, tier.Key);
        }

        var agentsText = AgentBlocks.SetAgentsBlock(agentsBefore, block, tier.Source, tier.Tier, version, tier.Order, orders, request.InsertBlock);

        // Each block in a shared file, and each this tier's earlier sync wrote and this one does not.
        var blockTexts = new OrderedText();
        foreach (var fileBlock in fileBlocks)
        {
            var full = AgentText.CheckoutPath(targetRoot, fileBlock.Target);
            var current = File.Exists(full) ? AgentText.Read(full) : string.Empty;
            if (replaced is not null)
            {
                current = AgentBlocks.RenameFileBlock(current, fileBlock.Target, replaced.Key, tier.Key);
            }

            var text = AgentText.Normalise(AgentText.Read(Path.Combine(sourceRoot, fileBlock.Source)));
            blockTexts[fileBlock.Target] = AgentBlocks.SetFileBlock(current, fileBlock.Target, text, tier.Source, tier.Tier, SourcePath(fileBlock.Source), tier.Order, orders, request.InsertBlock);
        }

        var droppedBlocks = new OrderedText();
        if (previous is not null)
        {
            foreach (var (path, _) in previous.Blocks)
            {
                if (blockTexts.Contains(path) || copies.Contains(path))
                {
                    continue;
                }

                var full = Path.Combine(targetRoot, path);
                if (File.Exists(full))
                {
                    droppedBlocks[path] = AgentBlocks.RemoveFileBlock(AgentText.Read(full), path, previous.Key);
                }
            }
        }

        AgentText.Write(agentsPath, agentsText);
        var blockHash = AgentText.TextHash(AgentBlocks.AgentsBlocks(agentsText).First(found => found.Key == tier.Key).Text);

        var writtenBlocks = new OrderedText();
        foreach (var (path, text) in blockTexts)
        {
            AgentText.Write(Path.Combine(targetRoot, path), text);
            writtenBlocks[path] = AgentText.TextHash(AgentBlocks.FileBlocks(text, path).First(found => found.Key == tier.Key).Text);
        }

        foreach (var skill in skills)
        {
            foreach (var folder in SkillFolders)
            {
                var destination = Path.Combine(targetRoot, $"{folder}/{skill}");
                if (Directory.Exists(destination))
                {
                    Directory.Delete(destination, recursive: true);
                }
                else if (File.Exists(destination))
                {
                    File.Delete(destination);
                }
            }
        }

        var written = new OrderedText();
        foreach (var (path, text) in copies)
        {
            var full = Path.Combine(targetRoot, path);
            if (verbatim.TryGetValue(path, out var from))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.Copy(from, full, overwrite: true);
                written[path] = AgentText.CopyHash(full);
            }
            else
            {
                AgentText.Write(full, AgentText.Normalise(text));
                written[path] = AgentText.TextHash(text);
            }
        }

        // Delete what this tier's earlier sync wrote and this one did not.
        var removed = 0;
        if (previous is not null)
        {
            foreach (var (path, _) in previous.Files)
            {
                if (written.Contains(path) || writtenBlocks.Contains(path))
                {
                    continue;
                }

                var full = Path.Combine(targetRoot, path);
                if (File.Exists(full))
                {
                    File.Delete(full);
                    removed++;
                }

                for (var directory = Path.GetDirectoryName(full);
                    directory is not null && directory.Length > targetRoot.Length && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any();
                    directory = Path.GetDirectoryName(directory))
                {
                    Directory.Delete(directory);
                }
            }

            // A block no longer copied leaves the file's other settings; a file left empty goes.
            foreach (var (path, text) in droppedBlocks)
            {
                var full = Path.Combine(targetRoot, path);
                if (text.Trim().Length > 0)
                {
                    AgentText.Write(full, text);
                }
                else
                {
                    File.Delete(full);
                }

                removed++;
            }

            records.Remove(previous);
        }

        records.Add(new TierRecord(tier.Source, tier.Tier, tier.Order, version, tier.Pin, blockHash, writtenBlocks.Pairs, written.Pairs));
        SyncedState.Write(targetRoot, records);

        var blocksNote = writtenBlocks.Count > 0 ? $" and in {string.Join(", ", writtenBlocks.Keys)}" : string.Empty;
        var replacedNote = replaced is null ? string.Empty : $" in place of {replaced.Key}";
        log.WriteLine($"Copied {tier.Key} at {version} into {targetRoot}{replacedNote}: its block in AGENTS.md{blocksNote}, {written.Count} files, {removed} removed.");
        var pin = TierPins.Read(targetRoot, tier.Source, tier.Pin);
        if (pin.Version is null)
        {
            log.WriteLine($"This repository pins no version of {tier.Key}: it has {pin.Description}. check-agent-standards fails until it pins {version}.");
        }
        else if (!string.Equals(pin.Version, version, StringComparison.OrdinalIgnoreCase))
        {
            log.WriteLine($"This repository pins {pin.Description}. check-agent-standards fails until the pin and the copies match.");
        }

        // A shared file's note names its source but not the version, which synced.json records, so
        // the copy changes only when the file does.
        string SharedFileText(TierPart file)
        {
            var text = AgentText.Normalise(AgentText.Read(Path.Combine(sourceRoot, file.Source)));
            var note = $"Copied from {tier.Source} {SourcePath(file.Source)}. Change it there; the check-agent-standards action fails on local edits.";
            switch (AgentText.CommentStyle(file.Target))
            {
                case "<!--":
                    // Front matter, as in an issue template, must stay first, so the note goes after it.
                    var front = FrontMatter().Match(text);
                    return front.Success ? $"{front.Value}\n<!-- {note} -->\n{text[front.Length..]}" : $"<!-- {note} -->\n\n{text}";
                case "#":
                    return $"# {note}\n{text}";
                default:
                    return text;
            }
        }
    }

    private static string List(List<string> items) => items.Count > 0 ? string.Join(", ", items) : "none";

    [GeneratedRegex(@"\A---\n[\s\S]*?\n---\n")]
    private static partial Regex FrontMatter();

    /// <summary>Text by path, in the order first set, with keys that ignore case.</summary>
    private sealed class OrderedText : IEnumerable<KeyValuePair<string, string>>
    {
        private readonly List<KeyValuePair<string, string>> _items = [];

        public int Count => _items.Count;

        public IEnumerable<string> Keys => _items.Select(item => item.Key);

        public IReadOnlyList<KeyValuePair<string, string>> Pairs => _items;

        public string this[string key]
        {
            set
            {
                var index = _items.FindIndex(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    _items[index] = new(_items[index].Key, value);
                }
                else
                {
                    _items.Add(new(key, value));
                }
            }
        }

        public bool Contains(string key) => _items.Exists(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _items.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
