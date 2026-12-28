namespace Standards.Tests;

/// <summary>A full object ID is 40 or 64 lowercase hex characters, and nothing else is.</summary>
public sealed class CommitIdTests
{
    [Theory]
    [InlineData(40, true)]
    [InlineData(64, true)]
    [InlineData(0, false)]
    [InlineData(7, false)]
    [InlineData(39, false)]
    [InlineData(41, false)]
    [InlineData(63, false)]
    [InlineData(65, false)]
    public void Only_the_two_lengths_are_full(int length, bool full) => Assert.Equal(full, CommitId.IsFull(new string('a', length)));

    [Theory]
    [InlineData('A')]
    [InlineData('g')]
    [InlineData(' ')]
    public void Only_lowercase_hex_is_an_ID(char character)
    {
        Assert.False(CommitId.IsFull(character + new string('a', 39)));
        Assert.False(CommitId.IsFull(new string('a', 63) + character));
    }

    [Fact]
    public void A_line_break_after_an_ID_is_not_part_of_one()
    {
        Assert.False(CommitId.IsFull(new string('a', 40) + "\n"));
        Assert.False(CommitId.IsFull(null));
    }

    /// <summary>The tool checks an ID with <see cref="CommitId"/> alone, so no check is left that takes one length.</summary>
    [Fact]
    public void No_other_code_counts_an_IDs_characters()
    {
        var source = Path.Combine(RepositoryFiles.Root, "src", "Standards");
        var found = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) != "CommitId.cs" && !Path.GetRelativePath(source, file).StartsWith("obj", StringComparison.Ordinal))
            .Where(file => File.ReadAllText(file) is var text && (text.Contains("{40}", StringComparison.Ordinal) || text.Contains("{{40}}", StringComparison.Ordinal)))
            .Select(file => Path.GetRelativePath(source, file));

        Assert.Empty(found);
    }
}
