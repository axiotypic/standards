using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>A <c>uses:</c> line, with its target split into repository, path and ref.</summary>
/// <param name="Line">Its line number, from 1.</param>
/// <param name="Target">What follows <c>uses:</c>, such as <c>axiotypic/standards/actions/x@&lt;commit&gt;</c>.</param>
/// <param name="Repository">The target's owner/name, or empty when it names none.</param>
internal sealed record UsesReference(int Line, string Target, bool IsRelative, string Repository, string Path, string Ref)
{
    /// <summary>Each <c>uses:</c> line in <paramref name="text"/>, as the release's self-reference check finds them (OwnRelease.WorkflowReferences).</summary>
    public static IEnumerable<UsesReference> Find(string text)
    {
        var line = 1;
        var position = 0;
        foreach (Match match in ReleasePinCheck.UsesPattern().Matches(text))
        {
            line += text.AsSpan(position, match.Index - position).Count('\n');
            position = match.Index;
            var target = match.Groups["target"].Value;
            var parts = ReleasePinCheck.TargetPattern().Match(target);
            yield return new UsesReference(
                line,
                target,
                target.StartsWith("./", StringComparison.Ordinal),
                parts.Success ? $"{parts.Groups["owner"].Value}/{parts.Groups["repo"].Value}" : string.Empty,
                parts.Success ? parts.Groups["path"].Value : string.Empty,
                parts.Success ? parts.Groups["ref"].Value : string.Empty);
        }
    }
}

/// <summary>What the pin check found.</summary>
/// <param name="Checked">How many pins of the source it read; null when it ran from a checkout, not a release, and checked none.</param>
internal sealed record ReleasePinCheckResult(int? Checked, string Release, IReadOnlyList<string> Failures)
{
    public bool Passed => Failures.Count == 0;
}

/// <summary>
/// Fails a <c>uses:</c> line that pins the repository of these actions at anything but a release's commit, with
/// that release's tag in its comment: the first step of <c>check-agent-standards</c>.
/// </summary>
/// <remarks>
/// A pin to a commit on a pull request's branch, or to main between releases, takes code that was
/// never released. Each release commit carries eng/data/release.json, which
/// <c>release create</c> writes: its own version and every earlier release's tag and commit. A release
/// cannot name its own commit, so this check takes it from the ref the caller ran it at. For every
/// <c>uses: &lt;source&gt;/&lt;path&gt;@&lt;ref&gt;</c> line in a YAML file under the target's
/// .github, the ref must be a full commit ID, the ID must be this release's commit or an earlier
/// release's, and its <c># vX.Y.Z</c> comment must name that release. A pin to a later release than
/// the one this check runs from fails too. Run from a checkout of the source rather than a
/// release, which has no release.json, it checks nothing.
/// </remarks>
internal static partial class ReleasePinCheck
{
    /// <summary>Checks the pins in <paramref name="targetRoot"/>, writing what it found to the job.</summary>
    /// <param name="actionRef">
    /// The ref the caller ran the action at, github.action_ref. Empty or a tag falls back to the ref
    /// in the action's path, which the runner downloads to _actions/&lt;owner&gt;/&lt;repository&gt;/&lt;ref&gt;.
    /// </param>
    /// <param name="actionPath">The action's folder, github.action_path.</param>
    /// <param name="manifest">The release's record, eng/data/release.json beside the action.</param>
    /// <param name="source">The repository whose pins are checked.</param>
    public static ReleasePinCheckResult Run(string targetRoot, string actionRef, string actionPath, string manifest, string source, GitHubActions actions, TextWriter log)
    {
        if (!File.Exists(manifest))
        {
            log.WriteLine($"This check runs from a checkout of {source}, not one of its releases, so it checks no pins.");
            return new ReleasePinCheckResult(null, string.Empty, []);
        }

        var release = ReadManifest(manifest);
        var own = $"v{JsonFields.Text(release["version"])}";
        if (!TierManifest.ReleasePattern().IsMatch(own))
        {
            throw new AgentStandardsException($"{manifest} names no release version.");
        }

        // This release's own commit: the ref it was run at, or the one in its download path.
        string? ownCommit = null;
        if (CommitId.IsFull(actionRef))
        {
            ownCommit = actionRef;
        }
        else
        {
            var download = new Regex($"/_actions/{Regex.Escape(source)}/(?<ref>{CommitId.Pattern})/", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(10)).Match(actionPath.Replace('\\', '/'));
            if (download.Success)
            {
                ownCommit = download.Groups["ref"].Value;
            }
        }

        var byCommit = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<JsonNode?> entries = release["releases"] is JsonArray list ? list : [release["releases"]];
        foreach (var entry in entries.OfType<JsonObject>())
        {
            var commit = JsonFields.Text(Property(entry, "commit"));
            var tag = JsonFields.Text(Property(entry, "tag"));
            if (CommitId.IsFull(commit) && TierManifest.ReleasePattern().IsMatch(tag))
            {
                byCommit[commit] = tag;
            }
        }

        if (ownCommit is not null)
        {
            byCommit[ownCommit] = own;
        }

        targetRoot = System.IO.Path.GetFullPath(targetRoot);
        var failures = new List<string>();
        var count = 0;
        foreach (var file in TierPins.WorkflowFiles(targetRoot))
        {
            var text = File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal);
            var lines = text.Split('\n');
            var relative = AgentText.Relative(targetRoot, file);
            foreach (var reference in UsesReference.Find(text))
            {
                if (reference.IsRelative || !string.Equals(reference.Repository, source, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                count++;
                var where = $"{relative}:{reference.Line}";
                var line = lines[reference.Line - 1];
                var after = line[(line.IndexOf(reference.Target, StringComparison.Ordinal) + reference.Target.Length)..];
                var labelMatch = Label().Match(after);
                var label = labelMatch.Success ? labelMatch.Groups["label"].Value : null;
                var labelText = label is null ? "no # vX.Y.Z label" : $"# {label}";

                if (!CommitId.IsFull(reference.Ref))
                {
                    failures.Add($"{where}: {source} is used at @{reference.Ref}. Pin a release's full commit ID, of 40 or 64 characters, with its tag in a comment.");
                    continue;
                }

                if (!byCommit.TryGetValue(reference.Ref, out var tag))
                {
                    if (ownCommit is null && label == own)
                    {
                        actions.Warning($"{source} is pinned at {reference.Ref[..12]} # {own}, this check's own release, whose commit it cannot confirm: it was not run at a commit ID.", file: relative, line: reference.Line);
                        continue;
                    }

                    failures.Add($"{where}: {source} is pinned at {reference.Ref} ({labelText}), which is not {own}, the release this check runs from, or any release before it. Pin a release: a commit on a pull request's branch or on main was never released.");
                    continue;
                }

                if (label != tag)
                {
                    failures.Add($"{where}: {source} is pinned at {tag}'s commit, but labelled {labelText}. Label it # {tag}.");
                }
            }
        }

        foreach (var failure in failures)
        {
            actions.Error(failure);
        }

        if (failures.Count == 0)
        {
            log.WriteLine($"Every {source} pin ({count}) is a release's commit, labelled with its tag, up to {own}.");
        }

        return new ReleasePinCheckResult(count, own, failures);
    }

    /// <summary>The message the check fails with.</summary>
    public static string Summary(ReleasePinCheckResult result, string source) =>
        $"{result.Failures.Count} of {result.Checked} {source} pins name no release, or not the release they pin.";

    // ConvertFrom-Json gave an object whose property names ignore case.
    private static JsonObject ReadManifest(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
                ?? throw new AgentStandardsException($"{path} names no release version.");
        }
        catch (JsonException exception)
        {
            throw new AgentStandardsException($"{path} is not valid JSON: {exception.Message}", exception);
        }
    }

    private static JsonNode? Property(JsonObject entry, string name) =>
        entry.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    [GeneratedRegex(@"^(?<prefix>[ \t]*(?:-[ \t]+)?uses:[ \t]*)(?<quote>[""']?)(?<target>[^\s""'#]+)\k<quote>(?<rest>.*)$", RegexOptions.Multiline)]
    internal static partial Regex UsesPattern();

    [GeneratedRegex(@"^(?<owner>[^/@]+)/(?<repo>[^/@]+)(?:/(?<path>[^@]+))?@(?<ref>.+)$")]
    internal static partial Regex TargetPattern();

    // PowerShell's -match ignored case.
    [GeneratedRegex(@"#\s*(?<label>v\d+\.\d+\.\d+)(?:\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Label();
}
