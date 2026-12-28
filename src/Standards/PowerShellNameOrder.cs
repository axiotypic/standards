namespace Standards;

/// <summary>
/// The order PowerShell's <c>Sort-Object</c> gave names, such as hosts, branches, packages and
/// skip reasons, which compares with the culture, ignoring case. The CLI runs with invariant
/// globalization, whose comparisons are ordinal, so this reproduces that order for the characters
/// names use: whitespace and punctuation first, in the Unicode collation's order (<c>_</c> before
/// <c>-</c> before <c>.</c> before <c>/</c>), then digits, then letters, ignoring case. Any other
/// character follows, by code. Every command that reproduces a script's sorted output uses it.
/// </summary>
internal sealed class PowerShellNameOrder : IComparer<string>
{
    private const string Punctuation = " \t_-,;:!?.'\"()[]{}@*/\\&#%`^+<=>|~$";

    public static PowerShellNameOrder Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        for (var index = 0; index < Math.Min(x.Length, y.Length); index++)
        {
            var difference = Rank(x[index]).CompareTo(Rank(y[index]));
            if (difference != 0)
            {
                return difference;
            }
        }

        return x.Length.CompareTo(y.Length);
    }

    private static int Rank(char character)
    {
        var punctuation = Punctuation.IndexOf(character, StringComparison.Ordinal);
        if (punctuation >= 0)
        {
            return punctuation;
        }

        return character switch
        {
            >= '0' and <= '9' => 100 + (character - '0'),
            >= 'a' and <= 'z' => 200 + (character - 'a'),
            >= 'A' and <= 'Z' => 200 + (character - 'A'),
            _ => 1000 + character,
        };
    }
}
