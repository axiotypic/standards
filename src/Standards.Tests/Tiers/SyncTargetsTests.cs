using static Standards.Tests.Tiers.StandardsWork;

namespace Standards.Tests.Tiers;

/// <summary>
/// <c>targets</c>: the sync workflow's matrix from the targets file, filtered by
/// the repositories asked for.
/// </summary>
public sealed class SyncTargetsTests : IDisposable
{
    private readonly StandardsWork _work = new();
    private readonly FakeJob _job = new();
    private readonly string _targets;

    public SyncTargetsTests()
    {
        _targets = _work["targets.json"];
    }

    public void Dispose()
    {
        _job.Dispose();
        _work.Dispose();
    }

    private (int Exit, string Matrix) Targets(string path, string repositories = "")
    {
        var exit = _job.Run(IsolatedProcessRunner.Instance, "targets", "--targets-path", path, "--repositories", repositories);
        return (exit, _job.Outputs.GetValueOrDefault("targets") ?? string.Empty);
    }

    [Fact]
    public void No_targets_give_an_empty_matrix_so_a_release_has_nothing_to_sync()
    {
        File.WriteAllText(_targets, "{\"targets\":[]}");

        var (exit, matrix) = Targets(_targets);

        Assert.Equal(0, exit);
        Assert.Equal("[]", matrix);
        Assert.Contains("lists no targets, so there is nothing to sync.", _job.Log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_matrix_carries_each_targets_owner_base_and_tiers_and_the_filter_keeps_one()
    {
        File.WriteAllText(_targets, "{\"targets\":[{\"repository\":\"acme-org/a\",\"tiers\":[\"shared\",\"acme\"]},{\"repository\":\"acme-org/b\",\"base\":\"develop\",\"tiers\":[\"shared\"]}]}");

        Assert.Equal("[{\"repository\":\"acme-org/a\",\"owner\":\"acme-org\",\"name\":\"a\",\"base\":\"main\",\"tiers\":[\"shared\",\"acme\"]},{\"repository\":\"acme-org/b\",\"owner\":\"acme-org\",\"name\":\"b\",\"base\":\"develop\",\"tiers\":[\"shared\"]}]", Targets(_targets).Matrix);
        Assert.Equal("[{\"repository\":\"acme-org/b\",\"owner\":\"acme-org\",\"name\":\"b\",\"base\":\"develop\",\"tiers\":[\"shared\"]}]", Targets(_targets, " acme-org/b ").Matrix);
    }

    [Theory]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org/a\",\"tiers\":[\"shared\"]}]}", "acme-org/missing", "acme-org/missing is not a target in")]
    [InlineData("{\"targets\":[{\"repository\":\"other/repo\"}]}", "", "'other/repo' in .* is not a repository of acme-org.")]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org-other/repo\"}]}", "", "'acme-org-other/repo' in .* is not a repository of acme-org.")]
    [InlineData("{\"targets\":[\"acme-org/a\"]}", "", "'acme-org/a' in .* is not an object that names a repository.")]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org/a\",\"skills\":[\"create-pr\"]}]}", "", "acme-org/a has an unknown key 'skills' in")]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org/a\",\"tiers\":[\"shared\"]},{\"repository\":\"Acme-Org/A\"}]}", "", "Acme-Org/A is listed twice in")]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org/a\",\"base\":\"main;rm\"}]}", "", "acme-org/a has an invalid base 'main;rm'.")]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org/a\"}]}", "", "acme-org/a lists no tiers in")]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org/a\",\"tiers\":[]}]}", "", "acme-org/a lists no tiers in")]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org/a\",\"tiers\":[\"../shared\"]}]}", "", "acme-org/a's tier '../shared' in .* is not lowercase letters, digits and hyphens.")]
    [InlineData("{\"targets\":[{\"repository\":\"acme-org/a\",\"tiers\":[\"shared\",\"shared\"]}]}", "", "acme-org/a lists the tier shared twice in")]
    public void A_bad_target_or_filter_is_refused(string targets, string repositories, string message)
    {
        File.WriteAllText(_targets, targets);

        var (exit, _) = Targets(_targets, repositories);

        Assert.Equal(1, exit);
        Assert.Matches($"::error title=standards targets failed::{message}", _job.Log.ToString());
        Assert.Empty(_job.Outputs);
    }
}
