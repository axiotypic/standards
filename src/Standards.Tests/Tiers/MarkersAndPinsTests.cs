using Standards.Tiers;
using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// Markers that do not pair up are refused, in AGENTS.md and in a shared file, and
/// <c>raise-pins</c> moves only the source's pins, whichever object format each is in, keeping each line's
/// spacing and line endings.
/// </summary>
public sealed class MarkersAndPinsTests : IDisposable
{
    private readonly StandardsWork _work = new();

    public void Dispose() => _work.Dispose();

    [Theory]
    [InlineData("<!-- BEGIN acme-org/standards agents:shared v0.6.0 -->\nA\n<!-- END acme-org/standards agents:shared -->\n<!-- BEGIN acme-org/standards agents:shared v0.7.0 -->\nB\n<!-- END acme-org/standards agents:shared -->\n", "more than one acme-org/standards agents:shared block")]
    [InlineData("<!-- BEGIN acme-org/workflows agents v0.6.0. Copied from acme-org/workflows; change it there. -->\nA\n<!-- END acme-org/workflows agents -->\n", "names no tier")]
    [InlineData("<!-- BEGIN acme-org/code agents 1.0.0 -->\nA\n<!-- END acme-org/code agents -->\n", "names no tier")]
    [InlineData("A\n<!-- END acme-org/code agents:dotnet-service -->\n", "closes no block")]
    [InlineData("<!-- BEGIN acme-org/a agents:x 1 -->\n<!-- BEGIN acme-org/b agents:y 1 -->\n<!-- END acme-org/a agents:x -->\n<!-- END acme-org/b agents:y -->\n", "starts inside another block")]
    public void AGENTS_md_markers_that_do_not_pair_up_are_refused(string text, string message)
    {
        var refusal = Assert.Throws<AgentStandardsException>(() => AgentBlocks.AgentsBlocks(text));

        Assert.Contains(message, refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("# BEGIN acme-org/standards agents:shared\nA\n# END acme-org/standards agents:shared\n# BEGIN acme-org/standards agents:shared\nB\n# END acme-org/standards agents:shared\n", "more than one acme-org/standards agents:shared block")]
    [InlineData("A\n# END acme-org/standards agents:shared\n", "closes no block")]
    public void File_markers_that_do_not_pair_up_are_refused(string text, string message)
    {
        var refusal = Assert.Throws<AgentStandardsException>(() => AgentBlocks.FileBlocks(text, ".editorconfig"));

        Assert.Contains(message, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_tier_whose_id_starts_with_anothers_reads_as_its_own()
    {
        var block = Assert.Single(AgentBlocks.FileBlocks("# BEGIN acme-org/standards agents:shared-extra\nA\n# END acme-org/standards agents:shared-extra\n", ".editorconfig"));

        Assert.Equal("acme-org/standards agents:shared-extra", block.Key);
    }

    [Theory]
    [InlineData(ObjectFormat.Sha1, ObjectFormat.Sha1)]
    [InlineData(ObjectFormat.Sha256, ObjectFormat.Sha256)]
    // A source that moved to another object format.
    [InlineData(ObjectFormat.Sha1, ObjectFormat.Sha256)]
    [InlineData(ObjectFormat.Sha256, ObjectFormat.Sha1)]
    public void Raising_pins_changes_only_each_commit_and_label_of_the_source(string from, string to)
    {
        var pins = _work.NewTarget("pins");
        var old = PinnedCommit(from);
        var older = ObjectFormat.Id(from, 'f');
        var commit = ObjectFormat.Id(to, 'a');
        const string Checkout = "0123456789abcdef0123456789abcdef01234567";
        Write(Path.Combine(pins, ".github/workflows/ci.yml"), $"jobs:\r\n  a:\r\n    steps:\r\n      - uses: acme-org/standards/actions/check-agent-standards@{old} # v1.2.3\r\n      - uses: actions/checkout@{Checkout} # v7.0.1\r\n  b:\r\n    uses: acme-org/standards/.github/workflows/dotnet-ci.yml@{older}   #   v1.1.0\r\n");
        Write(Path.Combine(pins, ".github/workflows/other.yml"), $"jobs:\n  a:\n    steps:\n      - uses: actions/setup-node@{Checkout} # v5.0.0\n");

        var run = Run("raise-pins", "--target-root", pins, "--version", "v1.3.0", "--commit", commit);

        Assert.True(run.Passed, run.Text);
        Assert.Equal($"Raised acme-org/standards pins to v1.3.0 ({commit}) in 1 files.\n", run.Text);
        Assert.Equal([".github/workflows/ci.yml"], TierPins.Raise(_work.Copy(pins, "again"), "acme-org/standards", "v1.4.0", commit));
        Assert.Equal(
            $"jobs:\r\n  a:\r\n    steps:\r\n      - uses: acme-org/standards/actions/check-agent-standards@{commit} # v1.3.0\r\n      - uses: actions/checkout@{Checkout} # v7.0.1\r\n  b:\r\n    uses: acme-org/standards/.github/workflows/dotnet-ci.yml@{commit}   #   v1.3.0\r\n",
            Read(Path.Combine(pins, ".github/workflows/ci.yml")));
        Assert.Equal("v1.3.0", TierPins.Read(pins, "acme-org/standards", TierPin.Workflows()).Version);
        AssertRefused(Run("raise-pins", "--target-root", pins, "--version", "v1.3", "--commit", commit), @"v1\.3");
    }

    [Theory]
    [InlineData(39)]
    [InlineData(41)]
    [InlineData(63)]
    [InlineData(65)]
    public void An_ID_of_any_other_length_is_neither_a_pin_nor_one_to_raise_to(int length)
    {
        var pins = _work.NewTarget("lengths");
        var id = new string('a', length);
        Write(Path.Combine(pins, ".github/workflows/ci.yml"), $"      - uses: acme-org/standards/actions/x@{id} # v1.2.3\n");

        Assert.Null(TierPins.Read(pins, "acme-org/standards", TierPin.Workflows()).Version);
        Assert.Empty(TierPins.Raise(pins, "acme-org/standards", "v1.3.0", PinnedCommit()));
        AssertRefused(Run("raise-pins", "--target-root", pins, "--version", "v1.3.0", "--commit", id), "is not a full commit ID, of 40 or 64 lowercase characters");
    }

    [Fact]
    public void A_hidden_workflow_file_is_neither_read_nor_raised()
    {
        var pins = _work.NewTarget("hidden");
        var hidden = Path.Combine(pins, ".github/workflows/.hidden.yml");
        Write(hidden, "      - uses: acme-org/standards/actions/x@0123456789abcdef0123456789abcdef01234567 # v1.2.3\n");
        FixtureFileSystem.MarkHiddenOnWindows(hidden);

        Assert.Empty(TierPins.Raise(pins, "acme-org/standards", "v1.3.0", PinnedCommit()));
        Assert.Null(TierPins.Read(pins, "acme-org/standards", TierPin.Workflows()).Version);
    }
}
