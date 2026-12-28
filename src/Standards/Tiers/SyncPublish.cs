using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>A change a sync left that is more than a new release's labels.</summary>
internal sealed record SyncChange(string Path, string Reason);

/// <summary>A repository whose standards and pins a sync moves, as owner/name, and a checkout of it with the history of both releases.</summary>
internal sealed record SyncSource(string Repository, string Checkout);

/// <summary>
/// Commits a sync's changes in a target checkout and opens or updates its pull request: the last
/// step of a sync. <see cref="Changes"/> decides whether a release changes more than its labels.
/// </summary>
internal static partial class SyncPublish
{
    /// <summary>
    /// Does nothing when the checkout has no changes, or, given <paramref name="sources"/>, when the
    /// changes are only the release's labels: the copies' version, docs/agents/synced.json, and pins
    /// whose action did not change. An open pull request from an earlier release stays as it is. With
    /// <paramref name="dryRun"/>, only reports the changed files. Otherwise it commits to the branch
    /// <paramref name="settings"/> names, force-pushes it, and opens a draft pull request against
    /// <paramref name="baseBranch"/>, or updates the open one. gh reads its token from GH_TOKEN.
    /// </summary>
    /// <param name="sources">The settings' own repository, and any other whose standards the sync copied. None counts every change.</param>
    public static void Run(
        IProcessRunner processes,
        GitHubActions actions,
        StandardsSettings settings,
        TextWriter log,
        string targetRoot,
        string repository,
        string baseBranch,
        string version,
        string author,
        IReadOnlyList<SyncSource> sources,
        bool dryRun)
    {
        if (!settings.Sync.Owns(repository))
        {
            throw new AgentStandardsException($"'{repository}' is not a repository of {string.Join(" or ", settings.Sync.Owners)}.");
        }

        if (!ReleasePattern().IsMatch(version))
        {
            throw new AgentStandardsException($"'{version}' is not a release such as v1.2.3.");
        }

        var source = settings.Repository;
        var branch = settings.Sync.Branch;
        var title = settings.Sync.Title.Replace("{version}", version, StringComparison.Ordinal);
        var target = new GitRepository(processes, targetRoot);

        static string DisplayPath(string path)
        {
            var line = path.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
            return line.Contains('`') ? $"<code>{System.Net.WebUtility.HtmlEncode(line)}</code>" : $"`{line}`";
        }

        void Summary(string text)
        {
            log.WriteLine(text);
            if (actions.Variable("GITHUB_STEP_SUMMARY").Length > 0)
            {
                actions.AppendSummary(text);
            }
        }

        var changes = StatusLines(target);
        if (changes.Length == 0)
        {
            Summary($"{repository} already has the agent standards at {version}.");
            return;
        }

        Summary($"{repository} changes at {version}:\n\n" + string.Join('\n', changes.Select(change => $"- {DisplayPath(change[3..])}")));
        if (sources.Count > 0)
        {
            var substance = Changes(processes, targetRoot, sources);
            if (substance.Count == 0)
            {
                Summary("Only the release's labels change, so there is no pull request: no copy differs, and no pinned action changed since the pinned release.");
                return;
            }

            Summary("These change more than the labels:\n\n" + string.Join('\n', substance.Select(change => $"- {DisplayPath(change.Path)}: {change.Reason}")));
        }

        if (dryRun)
        {
            Summary("Dry run: nothing pushed.");
            return;
        }

        var others = sources.Select(item => item.Repository).Where(name => !string.Equals(name, source, StringComparison.OrdinalIgnoreCase)).ToList();
        var alsoFrom = string.Concat(others.Select(name => $" and [{name}](https://github.com/{name})"));
        var pins = string.Join(" and ", others.Prepend(source).Select(name => $"`{name}`"));
        var body = $"""
            This copies the agent standards from [{source} `{version}`](https://github.com/{source}/releases/tag/{version}){alsoFrom}: their blocks in `AGENTS.md`, their guides under `docs`, their skills in `.agents/skills` and `.claude/skills`, and the shared files this repository asks for in `{AgentText.OptionsPath}`. It moves the {pins} pins under `.github` to the same {(others.Count > 0 ? "releases" : "release")}, so `check-agent-standards` passes.

            Change the copies in [{source}](https://github.com/{source}){alsoFrom.Replace(" and ", " or ", StringComparison.Ordinal)}, not here. The next release that changes them opens another pull request like this one.

            ## Deployment

            None. Agent instructions, shared editor and spelling settings, and workflow pins only.
            """;

        target.Run("switch", "--force-create", branch);
        target.Run("add", "--all");
        target.Run("-c", $"user.name={author}", "-c", $"user.email={author}@users.noreply.github.com", "commit", "--quiet", "--message", title);
        target.Run("push", "--force", "--end-of-options", "origin", $"HEAD:refs/heads/{branch}");

        var gh = new GitHubCli(processes);
        var bodyPath = Path.Combine(Path.GetTempPath(), $"agent-sync-{Guid.NewGuid()}.md");
        try
        {
            AgentText.Write(bodyPath, body.ReplaceLineEndings("\n"));
            var existing = gh.Run("pr", "list", "--repo", repository, "--head", branch, "--state", "open", "--json", "number", "--jq", ".[0].number // empty").Trim();
            if (existing.Length > 0)
            {
                gh.Run("pr", "edit", existing, "--repo", repository, "--title", title, "--body-file", bodyPath);
                Summary($"Updated {repository}#{existing}.");
            }
            else
            {
                var url = gh.Run("pr", "create", "--repo", repository, "--draft", "--base", baseBranch, "--head", branch, "--title", title, "--body-file", bodyPath).Trim();
                Summary($"Opened {url}.");
            }
        }
        finally
        {
            File.Delete(bodyPath);
        }
    }

    /// <summary>
    /// The changes a sync left in <paramref name="targetRoot"/>, a git checkout, that are more than a
    /// new release's labels. None means a pull request would only relabel.
    /// </summary>
    /// <remarks>
    /// A release that changes none of a repository's copies still moves their version: the copy
    /// notes, the AGENTS.md markers, docs/agents/synced.json and the <c>uses:</c> pins. Those alone
    /// are not worth a pull request. A change counts when a file is added or
    /// deleted; when a file differs once the copy notes' and markers' versions are set aside
    /// (synced.json records the other files, so it never counts alone); or when a pin moves to a
    /// release whose action or reusable workflow differs from the one pinned before. That compares
    /// the <c>main</c> commits the two releases were built from, over the files and same-repository
    /// actions the pinned one runs. A pin whose old commit its source's checkout lacks counts, and so
    /// does a pin of a repository that is not among <paramref name="sources"/>.
    /// </remarks>
    /// <param name="sources">Each repository whose pins the sync moved, with a full-depth clone of it.</param>
    public static IReadOnlyList<SyncChange> Changes(IProcessRunner processes, string targetRoot, IReadOnlyList<SyncSource> sources)
    {
        var target = new GitRepository(processes, targetRoot);
        var histories = sources.ToDictionary(item => item.Repository, item => new GitRepository(processes, item.Checkout), StringComparer.Ordinal);
        var pin = new Regex($@"^(?<lead>[ \t]*(?:-[ \t]+)?uses:[ \t]*(?<source>{string.Join('|', histories.Keys.Select(Regex.Escape))})/(?<path>[^@\s]+)@)(?<commit>{CommitId.Pattern})(?<between>[ \t]*#[ \t]*)v\d+\.\d+\.\d+(?<rest>[ \t]*)$", RegexOptions.None, TimeSpan.FromSeconds(10));
        var releaseSources = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var pinChanges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<SyncChange>();

        foreach (var entry in StatusLines(target))
        {
            var code = entry[..2];
            var path = entry[3..];
            if (code.AsSpan().IndexOfAny('?', 'A', 'a') >= 0)
            {
                found.Add(new SyncChange(path, "added"));
                continue;
            }

            if (code.AsSpan().IndexOfAny('D', 'd') >= 0)
            {
                found.Add(new SyncChange(path, "deleted"));
                continue;
            }

            if (string.Equals(path, AgentText.StatePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var full = Path.Combine(targetRoot, path);
            if (code.Contains('T') || (File.GetAttributes(full) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                found.Add(new SyncChange(path, "changed"));
                continue;
            }

            var before = AgentText.Normalise(target.Run("show", "--end-of-options", $"HEAD:{path}"));
            var after = AgentText.Normalise(AgentText.Read(full));
            var beforeLines = before.TrimEnd('\n').Split('\n').Select(Unlabel).ToList();
            var afterLines = after.TrimEnd('\n').Split('\n').Select(Unlabel).ToList();
            if (beforeLines.Count != afterLines.Count)
            {
                found.Add(new SyncChange(path, "changed"));
                continue;
            }

            string? reason = null;
            for (var index = 0; index < beforeLines.Count && reason is null; index++)
            {
                if (beforeLines[index] == afterLines[index])
                {
                    continue;
                }

                var old = pin.Match(beforeLines[index]);
                var raised = pin.Match(afterLines[index]);
                if (!(old.Success && raised.Success && old.Groups["lead"].Value == raised.Groups["lead"].Value && old.Groups["rest"].Value == raised.Groups["rest"].Value))
                {
                    reason = "changed";
                    continue;
                }

                // The lines agree up to the commit, so both pin the same repository.
                var source = old.Groups["source"].Value;
                var history = histories[source];
                var pinned = old.Groups["path"].Value;
                var from = old.Groups["commit"].Value;
                var to = raised.Groups["commit"].Value;
                var key = $"{source}/{pinned}@{from}..{to}";
                if (!pinChanges.TryGetValue(key, out var change))
                {
                    foreach (var commit in new[] { from, to })
                    {
                        if (!releaseSources.ContainsKey(commit))
                        {
                            releaseSources[commit] = ReleaseSource(history, commit);
                        }
                    }

                    var fromSource = releaseSources[from];
                    var toSource = releaseSources[to];
                    if (fromSource is null || toSource is null)
                    {
                        change = $"the {pinned} pin moves from {from}, which this {source} history lacks";
                    }
                    else
                    {
                        var paths = PinPaths(history, source, toSource, pinned).Concat(PinPaths(history, source, fromSource, pinned)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        var diff = history.TryRun(["diff", "--quiet", "--end-of-options", fromSource, toSource, "--", .. paths]);
                        change = diff.ExitCode switch
                        {
                            0 => string.Empty,
                            1 => $"{pinned} changed",
                            _ => $"{pinned} could not be compared",
                        };
                    }

                    pinChanges[key] = change;
                }

                if (change.Length > 0)
                {
                    reason = change;
                }
            }

            if (reason is not null)
            {
                found.Add(new SyncChange(path, reason));
            }
        }

        return found;
    }

    /// <summary>
    /// The <c>main</c> commit a release commit was built from, which its <c>Release-Source:</c>
    /// trailer names, or the commit itself when it has none, such as v0.1.0. Null for a commit the
    /// repository does not have.
    /// </summary>
    private static string? ReleaseSource(GitRepository history, string commit)
    {
        if (!history.TryRun("cat-file", "-e", "--end-of-options", $"{commit}^{{commit}}").Succeeded)
        {
            return null;
        }

        var source = history.Run("log", "-1", "--format=%(trailers:key=Release-Source,valueonly)", "--end-of-options", commit).Replace("\n", string.Empty, StringComparison.Ordinal).Replace("\r", string.Empty, StringComparison.Ordinal).Trim();
        return CommitId.IsFull(source) ? source : commit;
    }

    /// <summary>
    /// The scripts an action builds and runs the tool with, and what each reads from its release: the
    /// tool's source and settings. Those are compared as paths. The scripts name src as a whole, so
    /// following their own paths would read each C# file for references, and count the tests.
    /// </summary>
    private static readonly Dictionary<string, string[]> ToolScripts = new(StringComparer.Ordinal)
    {
        ["actions/_shared/Get-StandardsSdk.ps1"] = ["src/global.json"],
        ["actions/_shared/Invoke-Standards.ps1"] = ["src/Standards", ":(top,glob)src/*", "standards.json"],
    };

    /// <summary>
    /// The paths in the source repository, at <paramref name="commit"/>, that the action or reusable
    /// workflow at <paramref name="path"/> runs: its folder or file, the files it reaches through
    /// <c>../</c> paths, and the actions and workflows of the same repository it uses as
    /// <c>&lt;source&gt;/&lt;path&gt;@main</c>, followed transitively.
    /// </summary>
    private static List<string> PinPaths(GitRepository history, string source, string commit, string path)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(path.Trim('/'));
        var self = new Regex($@"{Regex.Escape(source)}/(?<path>[A-Za-z0-9_./-]+)@main\b", RegexOptions.None, TimeSpan.FromSeconds(10));
        while (queue.Count > 0)
        {
            var next = queue.Dequeue();
            if (!seen.Add(next))
            {
                continue;
            }

            var listing = history.TryRun("ls-tree", "-r", "--name-only", "--end-of-options", commit, "--", next);
            var files = listing.Succeeded ? listing.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            foreach (var file in files)
            {
                if (ToolScripts.TryGetValue(file, out var reads))
                {
                    seen.UnionWith(reads);
                    continue;
                }

                var shown = history.TryRun("show", "--end-of-options", $"{commit}:{file}");
                var text = shown.Succeeded ? shown.StandardOutput : string.Empty;
                foreach (Match match in self.Matches(text))
                {
                    queue.Enqueue(match.Groups["path"].Value.Trim('/'));
                }

                var folder = (Path.GetDirectoryName(file) ?? string.Empty).Replace('\\', '/');
                foreach (Match match in RelativeReference().Matches(text))
                {
                    var parts = folder.Length > 0 ? folder.Split('/').ToList() : [];
                    var inside = true;
                    foreach (var part in match.Groups["path"].Value.Split('/'))
                    {
                        if (part == "..")
                        {
                            if (parts.Count == 0)
                            {
                                inside = false;
                                break;
                            }

                            parts.RemoveAt(parts.Count - 1);
                        }
                        else
                        {
                            parts.Add(part);
                        }
                    }

                    if (inside && parts.Count > 0)
                    {
                        queue.Enqueue(string.Join('/', parts));
                    }
                }
            }
        }

        return seen.OrderBy(item => item, NameOrder.Instance).ToList();
    }

    // Porcelain status lines, each kept whole: the leading space of " M path" is part of its code.
    private static string[] StatusLines(GitRepository target) =>
        target.Run("status", "--porcelain", "-z", "--no-renames", "--untracked-files=all").Split('\0', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A line with the version in a copy note or AGENTS.md marker set aside.</summary>
    private static string Unlabel(string line) =>
        Marker().Replace(CopyNote().Replace(line, "${lead}<version>${tail}"), "${lead}<version>${tail}");

    [GeneratedRegex(@"(?<lead><!-- Copied from \S+ \S+ at )v?\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.+-]+)?(?<tail>\.)")]
    private static partial Regex CopyNote();

    [GeneratedRegex(@"(?<lead><!-- BEGIN \S+ agents:\S+ )v?\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.+-]+)?(?<tail> -->)")]
    private static partial Regex Marker();

    [GeneratedRegex(@"(?<path>(?:\.\./)+[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*)")]
    private static partial Regex RelativeReference();

    [GeneratedRegex(@"^v\d+\.\d+\.\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex ReleasePattern();
}
