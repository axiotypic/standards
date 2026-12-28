using System.Text.RegularExpressions;

namespace Standards;

/// <summary>
/// A full Git object ID, such as a commit's or a tree's: 40 lowercase hex characters in a SHA-1
/// repository, or 64 in a SHA-256 one. Every check of an ID reads it here, so that none of them
/// expects one length: a repository of either format can pin an action in one of the other.
/// </summary>
internal static partial class CommitId
{
    /// <summary>
    /// Matches an ID within a longer pattern. What follows it there must not be a hex digit, or an
    /// ID of another length would match in part.
    /// </summary>
    public const string Pattern = "(?:[0-9a-f]{64}|[0-9a-f]{40})";

    /// <summary>Whether <paramref name="text"/> is a full ID and nothing else.</summary>
    public static bool IsFull(string? text) => text is not null && Full().IsMatch(text);

    [GeneratedRegex($@"^{Pattern}\z")]
    private static partial Regex Full();
}
