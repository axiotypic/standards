using System.Text;
using System.Text.RegularExpressions;
using Standards.Tiers;

namespace Standards.OwnRelease;

/// <summary>
/// Finds, checks and rewrites the references this repository makes to its own actions and reusable
/// workflows. An action or reusable workflow here that uses another one from this repository names
/// it in full, at <c>main</c>:
/// <code>
/// uses: axiotypic/standards/actions/check-agent-standards@main
/// uses: axiotypic/standards/.github/workflows/example.yml@main
/// </code>
/// A <c>./</c> reference would resolve against the calling repository's checkout, not this
/// repository. A release rewrites each <c>@main</c> to the release's tag in the commit the tag
/// points at, so a release only ever runs its own code. See README.md, "Releases".
/// </summary>
internal static partial class WorkflowReferences
{
    /// <summary>The bytes a rewritten file is written with: UTF-8 without a byte order mark.</summary>
    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// The files whose <c>uses:</c> lines a release rewrites, relative to <paramref name="root"/>
    /// with <c>/</c>: every workflow directly under .github/workflows, where GitHub reads them, and
    /// every action.yml or action.yaml under actions.
    /// </summary>
    public static IReadOnlyList<string> Files(string root)
    {
        var files = new List<string>();
        var workflows = Path.Combine(root, ".github", "workflows");
        if (Directory.Exists(workflows))
        {
            files.AddRange(Directory.EnumerateFiles(workflows)
                .Where(file => Path.GetExtension(file).ToLowerInvariant() is ".yml" or ".yaml"));
        }

        var actions = Path.Combine(root, "actions");
        if (Directory.Exists(actions))
        {
            files.AddRange(Directory.EnumerateFiles(actions, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetFileName(file).ToLowerInvariant() is "action.yml" or "action.yaml"));
        }

        return files
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .OrderBy(file => file, PowerShellNameOrder.Instance)
            .ToList();
    }

    /// <summary>
    /// A message for each reference in <paramref name="root"/> that breaks the convention: a
    /// reference to this repository is spelled exactly <c>&lt;repository&gt;/&lt;path&gt;@&lt;ref&gt;</c>,
    /// and names an action folder with an action.yml, or a workflow file, that exists in the root. A
    /// composite action or reusable workflow never uses <c>./</c>, which would resolve against the
    /// caller's checkout; this repository's own CI may.
    /// </summary>
    public static IReadOnlyList<string> Problems(string root, string repository, string reference = "main")
    {
        var problems = new List<string>();
        foreach (var file in Files(root))
        {
            var text = File.ReadAllText(Path.Combine(root, file));
            var shared = file.StartsWith("actions/", StringComparison.Ordinal) || WorkflowCall().IsMatch(text);
            foreach (var uses in UsesReference.Find(text))
            {
                var where = $"{file}:{uses.Line}";
                if (uses.IsRelative)
                {
                    if (shared)
                    {
                        problems.Add($"{where}: '{uses.Target}' resolves against the caller's checkout. Use '{repository}/<path>@{reference}'.");
                    }

                    continue;
                }

                if (!string.Equals(uses.Repository, repository, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.Equals(uses.Repository, repository, StringComparison.Ordinal))
                {
                    problems.Add($"{where}: write '{uses.Repository}' as '{repository}'.");
                }

                if (!string.Equals(uses.Ref, reference, StringComparison.Ordinal))
                {
                    problems.Add($"{where}: '{uses.Target}' must use '@{reference}'. The release workflow pins it to the release's tag.");
                }

                var path = uses.Path.TrimEnd('/');
                var exists = ActionPath().IsMatch(path)
                    ? File.Exists(Path.Combine(root, path, "action.yml")) || File.Exists(Path.Combine(root, path, "action.yaml"))
                    : WorkflowPath().IsMatch(path) && File.Exists(Path.Combine(root, path));
                if (!exists)
                {
                    problems.Add($"{where}: '{uses.Target}' names no action or workflow in this repository.");
                }
            }
        }

        return problems;
    }

    /// <summary>
    /// Rewrites every reference to <paramref name="repository"/> at <paramref name="from"/> so it
    /// uses <paramref name="to"/> instead, leaving every other line, and every byte of a rewritten
    /// line other than the ref, unchanged. Throws when a reference to the repository uses any ref
    /// other than <paramref name="from"/>, because the release would then run code from another
    /// commit.
    /// </summary>
    public static string Convert(string text, string to, string repository, string from = "main")
    {
        var problems = new List<string>();
        var result = ReleasePinCheck.UsesPattern().Replace(text, match =>
        {
            var target = match.Groups["target"].Value;
            var parts = ReleasePinCheck.TargetPattern().Match(target);
            var named = $"{parts.Groups["owner"].Value}/{parts.Groups["repo"].Value}";
            if (!parts.Success || !string.Equals(named, repository, StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            if (!string.Equals(parts.Groups["ref"].Value, from, StringComparison.Ordinal))
            {
                problems.Add($"'{target}' uses '@{parts.Groups["ref"].Value}', not '@{from}'.");
                return match.Value;
            }

            var rewritten = string.Concat(target.AsSpan(0, target.Length - from.Length), to);
            var quote = match.Groups["quote"].Value;
            return $"{match.Groups["prefix"].Value}{quote}{rewritten}{quote}{match.Groups["rest"].Value}";
        });

        return problems.Count > 0 ? throw new ReleaseException(string.Join(' ', problems)) : result;
    }

    /// <summary>How many <c>uses:</c> lines in <paramref name="text"/> name <paramref name="repository"/>, in any case.</summary>
    public static int Count(string text, string repository) =>
        UsesReference.Find(text).Count(uses => string.Equals(uses.Repository, repository, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"(?m)^[ \t]*workflow_call[ \t]*:", RegexOptions.IgnoreCase)]
    private static partial Regex WorkflowCall();

    [GeneratedRegex(@"^actions/[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*$", RegexOptions.IgnoreCase)]
    private static partial Regex ActionPath();

    [GeneratedRegex(@"^\.github/workflows/[A-Za-z0-9_.-]+\.ya?ml$", RegexOptions.IgnoreCase)]
    private static partial Regex WorkflowPath();
}

/// <summary>A release cannot be chosen, built or published as asked. The message says why and what to do.</summary>
internal sealed class ReleaseException(string message) : CommandException(message);
