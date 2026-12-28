using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>What the check found: a line for each tier that passed, and one for each failure.</summary>
internal sealed record StandardsCheckResult(IReadOnlyList<string> Passes, IReadOnlyList<string> Failures)
{
    public bool Passed => Failures.Count == 0;
}

/// <summary>
/// Checks every tier of agent standards copied into a repository against its record and its pin:
/// the second step of <c>check-agent-standards</c>.
/// </summary>
/// <remarks>
/// For each tier that docs/agents/synced.json records, its AGENTS.md block, every block it keeps in
/// a shared file such as .editorconfig, and every file it copied must match the hashes the sync
/// recorded, so nothing was edited in place; line endings do not count. Its AGENTS.md block must be
/// marked with the recorded version, and that version must be the one the repository pins. A block,
/// in AGENTS.md or a shared file, that synced.json does not record fails too. A repository's own
/// sections, settings, guides and skills are not checked. It reads only the checkout.
/// </remarks>
internal static partial class StandardsCheck
{
    /// <summary>Checks <paramref name="targetRoot"/>. Throws an <see cref="AgentStandardsException"/> when it has adopted no standards.</summary>
    public static StandardsCheckResult Run(string targetRoot)
    {
        targetRoot = Path.GetFullPath(targetRoot);
        var state = SyncedState.Read(targetRoot)
            ?? throw new AgentStandardsException($"{AgentText.StatePath} is missing, so this repository has not adopted the agent standards.");

        var failures = new List<string>();
        var passes = new List<string>();

        var agentsPath = AgentText.CheckoutPath(targetRoot, "AGENTS.md");
        IReadOnlyList<AgentBlock> blocks = [];
        var agentsReadable = false;
        if (!File.Exists(agentsPath))
        {
            failures.Add("AGENTS.md is missing.");
        }
        else
        {
            try
            {
                blocks = AgentBlocks.AgentsBlocks(AgentText.Read(agentsPath));
                agentsReadable = true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Any error reading it is a failure, and the check goes on.
                failures.Add(exception.Message);
            }
        }

        // The blocks in each shared file that a tier records a block in, and in every file at the
        // root that takes # comments, such as .editorconfig, so a block whose record was removed is
        // still found. A file whose markers do not pair up is null. Paths ignore case.
        var fileBlocks = new Dictionary<string, IReadOnlyList<AgentBlock>?>(StringComparer.OrdinalIgnoreCase);
        var recordedBlockFiles = state.Tiers.SelectMany(tier => tier.Blocks.Select(pair => pair.Key));
        var rootHashFiles = AgentText.AllFilesIn(targetRoot).Select(Path.GetFileName).Where(name => AgentText.CommentStyle(name!) == "#").Select(name => name!);
        foreach (var path in SortUnique(recordedBlockFiles.Concat(rootHashFiles)))
        {
            var full = AgentText.CheckoutPath(targetRoot, path);
            if (!File.Exists(full))
            {
                continue;
            }

            try
            {
                fileBlocks[path] = AgentBlocks.FileBlocks(AgentText.Read(full), path);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Any error reading it is a failure, and the check goes on.
                failures.Add(exception.Message);
                fileBlocks[path] = null;
            }
        }

        foreach (var record in state.Tiers)
        {
            var key = record.Key;
            var before = failures.Count;

            if (agentsReadable)
            {
                var block = blocks.FirstOrDefault(found => found.Key == key);
                if (block is null)
                {
                    failures.Add($"AGENTS.md has lost its {key} block.");
                }
                else if (!Same(AgentText.TextHash(block.Text), record.AgentsBlock))
                {
                    failures.Add($"The {key} block in AGENTS.md has been edited. Change it in {record.Source}; add this repository's own rules in sections after the blocks.");
                }
                else if (block.Version != record.Version)
                {
                    failures.Add($"The {key} block in AGENTS.md is marked {block.Version}, but synced.json records {record.Version}.");
                }
            }

            foreach (var (path, hash) in record.Blocks.OrderBy(pair => pair.Key, NameOrder.Instance))
            {
                if (!fileBlocks.TryGetValue(path, out var found))
                {
                    failures.Add($"{path}, which holds a {key} block, is missing.");
                    continue;
                }

                if (found is null)
                {
                    continue;
                }

                var fileBlock = found.FirstOrDefault(block => block.Key == key);
                if (fileBlock is null)
                {
                    failures.Add($"{path} has lost its {key} block.");
                }
                else if (!Same(AgentText.TextHash(fileBlock.Text), hash))
                {
                    failures.Add($"The {key} block in {path} has been edited. Change it in {record.Source}; put this repository's own settings after its END line.");
                }
            }

            foreach (var (path, hash) in record.Files.OrderBy(pair => pair.Key, NameOrder.Instance))
            {
                var full = Path.Combine(targetRoot, path);
                if (!File.Exists(full))
                {
                    failures.Add($"{path}, from {key}, is missing.");
                }
                else if (!Same(AgentText.CopyHash(full), hash))
                {
                    failures.Add($"{path}, from {key}, has been edited. Change it in {record.Source}, or {LocalPlace(path)}.");
                }
            }

            var pin = TierPins.Read(targetRoot, record.Source, record.Pin);
            if (pin.Version is null)
            {
                failures.Add($"{key} is at {record.Version}, but this repository pins no version of it: it has {pin.Description}.");
            }
            else if (!Same(pin.Version, record.Version))
            {
                failures.Add($"{key} is at {record.Version}, but this repository pins {pin.Description}. Copy the tier at {pin.Version}, or pin {record.Version}.");
            }

            if (failures.Count == before)
            {
                var inFiles = record.Blocks.Count > 0
                    ? $", its blocks in {string.Join(", ", record.Blocks.Select(pair => pair.Key).OrderBy(path => path, NameOrder.Instance))}"
                    : string.Empty;
                passes.Add($"{key} {record.Version}: the block{inFiles} and {record.Files.Count} files match, and so does the pin, {pin.Description}.");
            }
        }

        foreach (var block in blocks.Where(block => !state.Tiers.Any(tier => tier.Key == block.Key)))
        {
            failures.Add($"AGENTS.md has a {block.Key} block that {AgentText.StatePath} does not record. Copy the tier with its sync, or remove the block.");
        }

        foreach (var path in fileBlocks.Keys.OrderBy(path => path, NameOrder.Instance))
        {
            foreach (var fileBlock in fileBlocks[path] ?? [])
            {
                if (!state.Tiers.Any(tier => tier.Key == fileBlock.Key && tier.Blocks.Any(pair => pair.Key == path)))
                {
                    failures.Add($"{path} has a {fileBlock.Key} block that {AgentText.StatePath} does not record. Copy it with its tier's sync, or remove the block.");
                }
            }
        }

        return new StandardsCheckResult(passes, failures);
    }

    /// <summary>The message the check fails with.</summary>
    public static string Summary(StandardsCheckResult result) =>
        $"{result.Failures.Count} agent standards checks failed: the copies differ from {AgentText.StatePath} or from this repository's pins. Change the standards at their source, and copy a tier again with its sync.";

    // PowerShell's -ne compared hashes and versions ignoring case.
    private static bool Same(string? first, string? second) => string.Equals(first ?? string.Empty, second ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    // As Sort-Object -Unique: sorted, and of two that differ only in case, the first kept.
    private static IEnumerable<string> SortUnique(IEnumerable<string> paths) =>
        paths.Order(NameOrder.Instance).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where a repository changes a copy's effect without editing it.</summary>
    private static string LocalPlace(string path)
    {
        var skill = SkillCopy().Match(path);
        if (skill.Success)
        {
            return $"add this repository's own steps in docs/agents/skills/{skill.Groups["skill"].Value}.md";
        }

        if (GuideCopy().IsMatch(path))
        {
            return $"add to it in docs/agents/guides/{Path.GetFileName(path)}";
        }

        return $"stop copying it: remove it from {AgentText.OptionsPath} if it is optional, and keep this repository's own version";
    }

    [GeneratedRegex(@"^\.(?:agents|claude)/skills/(?<skill>[^/]+)/")]
    private static partial Regex SkillCopy();

    // As PowerShell's -like 'docs/*.md', whose * crosses folders and which ignores case.
    [GeneratedRegex(@"^docs/.*\.md$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex GuideCopy();
}
