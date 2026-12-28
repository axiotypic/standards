namespace Standards.Tests.Testing;

/// <summary>
/// Git's two object formats, by the names <c>git init --object-format</c> takes. A test that reads
/// or writes a commit ID runs in both: this repository's own are SHA-256, and a repository it
/// checks may be either.
/// </summary>
public static class ObjectFormat
{
    /// <summary>40-character IDs.</summary>
    public const string Sha1 = "sha1";

    /// <summary>64-character IDs.</summary>
    public const string Sha256 = "sha256";

    /// <summary>An ID of the format's length, of one hex digit repeated.</summary>
    public static string Id(string format, char digit) => new(digit, Length(format));

    /// <summary>How many characters the format's IDs have.</summary>
    public static int Length(string format) => format switch
    {
        Sha1 => 40,
        Sha256 => 64,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Not a git object format."),
    };
}
