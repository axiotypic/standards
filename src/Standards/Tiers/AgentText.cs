using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Standards.Tiers;

/// <summary>
/// How the sync and the check read, hash and name the copies, so both agree byte for byte: text as
/// UTF-8 with line endings normalised to LF, and a copy kept byte for byte hashed with its byte
/// order mark.
/// </summary>
internal static partial class AgentText
{
    /// <summary>Where a repository records the tiers it copied.</summary>
    public const string StatePath = "docs/agents/synced.json";

    /// <summary>Where a repository asks for a tier's optional parts.</summary>
    public const string OptionsPath = "eng/data/agent-standards.json";

    /// <summary>The file at the root of a tier's source folder that describes it.</summary>
    public const string ManifestName = "tier.json";

    /// <summary>The tier.json format this tool's own tiers are in.</summary>
    public const string ManifestFormat = "agent-tier/3";

    /// <summary>The docs/agents/synced.json format a sync writes.</summary>
    public const string StateFormat = "agent-standards/2";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Text with CRLF and CR line endings as LF.</summary>
    public static string Normalise(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>The SHA-256 of a text's normalised UTF-8, in lowercase hex.</summary>
    public static string TextHash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalise(text))));

    /// <summary>
    /// The hash a sync records for a file it copied: of its text, with line endings normalised, and
    /// of its byte order mark when it has one. A copy kept byte for byte, such as the UTF-16
    /// spelling.dic Visual Studio reads, then counts as edited when it is saved in another encoding.
    /// </summary>
    public static string CopyHash(string path)
    {
        Span<byte> head = stackalloc byte[4];
        int read;
        using (var stream = File.OpenRead(path))
        {
            read = stream.ReadAtLeast(head, 4, throwOnEndOfStream: false);
        }

        string? bom = read >= 4 && head[0] == 0xFF && head[1] == 0xFE && head[2] == 0 && head[3] == 0 ? "utf-32le"
            : read >= 4 && head[0] == 0 && head[1] == 0 && head[2] == 0xFE && head[3] == 0xFF ? "utf-32be"
            : read >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? "utf-8"
            : read >= 2 && head[0] == 0xFF && head[1] == 0xFE ? "utf-16le"
            : read >= 2 && head[0] == 0xFE && head[1] == 0xFF ? "utf-16be"
            : null;
        var text = Read(path);
        return bom is null ? TextHash(text) : TextHash($"\0bom:{bom}\0{text}");
    }

    /// <summary>A file's text, decoded by its byte order mark or as UTF-8, as PowerShell's Get-Content -Raw reads it.</summary>
    public static string Read(string path) => File.ReadAllText(path, Utf8);

    /// <summary>Writes text as UTF-8 with no byte order mark.</summary>
    public static void Write(string path, string text)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, text, Utf8);
    }

    /// <summary>The name a tier goes by in markers and messages, such as <c>axiotypic/standards agents:shared</c>.</summary>
    public static string TierKey(string source, string tier) => $"{source} agents:{tier}";

    /// <summary>How a shared file takes a comment, by its extension: <c>&lt;!--</c>, <c>#</c>, or null for none.</summary>
    public static string? CommentStyle(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension.Length == 0)
        {
            extension = Path.GetFileName(path).ToLowerInvariant();
        }

        return extension switch
        {
            ".md" => "<!--",
            ".editorconfig" or ".gitattributes" or ".gitignore" or ".yml" or ".yaml" or ".toml" or ".psd1" or ".globalconfig" => "#",
            _ => null,
        };
    }

    /// <summary>Resolves a checkout path without entering Git metadata or following links.</summary>
    public static string CheckoutPath(string root, string relative)
    {
        var path = root;
        var parts = relative.Split('/');
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part is "" or "." or ".." || part.Contains('\\') || part.Contains(':')
                || part.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || (OperatingSystem.IsWindows() && (part.EndsWith('.') || part.EndsWith(' ')
                    || part.Equals("git~1", StringComparison.OrdinalIgnoreCase))))
            {
                throw new AgentStandardsException($"'{relative}' is not a checkout file path.");
            }

            path = Path.Combine(path, part);
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new AgentStandardsException($"'{relative}' follows a link at '{part}'.");
                }

                if (index < parts.Length - 1 && (attributes & FileAttributes.Directory) == 0)
                {
                    throw new AgentStandardsException($"'{relative}' needs a directory at '{part}'.");
                }
            }
            catch (FileNotFoundException)
            {
                // A new copy need not exist yet.
            }
            catch (DirectoryNotFoundException)
            {
                // Its parent folders may be new too.
            }
        }

        return path;
    }

    /// <summary>A path relative to its root, with forward slashes.</summary>
    public static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>
    /// The files under <paramref name="root"/>, as PowerShell's <c>Get-ChildItem -Recurse -File</c>
    /// lists them without <c>-Force</c>: hidden files and folders, which on Linux and macOS are
    /// those whose names start with a dot, are left out. Sorted by full path, as
    /// <c>Sort-Object FullName</c> sorts them.
    /// </summary>
    public static IReadOnlyList<string> VisibleFiles(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };
        return Directory.EnumerateFiles(root, "*", options)
            .OrderBy(file => file, NameOrder.Instance)
            .ToList();
    }

    /// <summary>The files directly in <paramref name="root"/>, hidden ones too, as <c>Get-ChildItem -File -Force</c> lists them.</summary>
    public static IReadOnlyList<string> AllFilesIn(string root) =>
        Directory.EnumerateFiles(root, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }).ToList();

    /// <summary>
    /// Whether <paramref name="path"/> is relative with forward slashes and no <c>.</c> or <c>..</c>
    /// part, as a tier names its files. Letters match in either case, as PowerShell's
    /// <c>-notmatch</c> did.
    /// </summary>
    public static bool IsRelativePath(string path) =>
        RelativePathPattern().IsMatch(path) && !path.Split('/').Any(part => part is "." or "..");

    /// <summary>
    /// Whether <paramref name="format"/> is tier.json's first format, which put an organisation's name
    /// before it. Its skills are copied under the names it gives them, whatever prefix the repository chooses.
    /// </summary>
    public static bool IsFirstManifestFormat(string format) => FirstManifestFormat().IsMatch(format);

    /// <summary>
    /// Whether <paramref name="format"/> is synced.json's format, with or without the organisation's
    /// name that was once before it. The two hold the same, so either is read, and the next sync
    /// writes the name out.
    /// </summary>
    public static bool IsStateFormat(string format) => AnyStateFormat().IsMatch(format);

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*$", RegexOptions.IgnoreCase)]
    private static partial Regex RelativePathPattern();

    [GeneratedRegex(@"^[a-z0-9]+-agent-tier/1\z")]
    private static partial Regex FirstManifestFormat();

    [GeneratedRegex(@"^(?:[a-z0-9]+-)?agent-standards/2\z")]
    private static partial Regex AnyStateFormat();
}

/// <summary>
/// The order PowerShell's <c>Sort-Object</c> gives paths and names, which the copies already in
/// repositories were recorded in: by the culture, ignoring case. The CLI runs with invariant globalization, whose
/// comparisons are ordinal, so this reproduces that order for the characters paths use:
/// punctuation first, in the Unicode collation's order (<c>_</c> before <c>-</c> before <c>.</c>
/// before <c>/</c>), then digits, then letters, ignoring case; then the shorter first, and, of two
/// that differ only in case, the one in lowercase first. Any other character follows, by code.
/// </summary>
internal sealed class NameOrder : IComparer<string>
{
    public static NameOrder Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        var order = PowerShellNameOrder.Instance.Compare(x, y);
        if (order != 0 || x is null || y is null)
        {
            return order;
        }

        for (var index = 0; index < x.Length; index++)
        {
            if (x[index] != y[index])
            {
                return char.IsLower(x[index]) ? -1 : 1;
            }
        }

        return 0;
    }
}

/// <summary>
/// An expected failure of the sync or the check, such as an edited copy or a manifest that names a
/// missing file. The command reports its message as one error annotation, with no stack trace.
/// </summary>
internal sealed class AgentStandardsException : Exception
{
    public AgentStandardsException(string message)
        : base(message)
    {
    }

    public AgentStandardsException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public AgentStandardsException()
    {
    }
}
