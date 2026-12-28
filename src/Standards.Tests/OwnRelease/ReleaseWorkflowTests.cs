namespace Standards.Tests.OwnRelease;

/// <summary>
/// How release.yml wires the release commands. A release workflow runs only on a real release, so
/// these read the file.
/// </summary>
public sealed class ReleaseWorkflowTests
{
    private const string Launcher = "./actions/_shared/Invoke-Standards.ps1";

    private static readonly string Workflow =
        File.ReadAllText(Path.Combine(RepositoryFiles.Root, ".github", "workflows", "release.yml")).Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public void It_runs_only_by_hand_and_only_from_main()
    {
        Assert.Matches(@"\non:\n  workflow_dispatch:\n", Workflow);
        Assert.DoesNotMatch(@"\n  (?:schedule|push|pull_request|pull_request_target|repository_dispatch|workflow_run):", Workflow);
        Assert.Contains("if: ${{ github.ref != 'refs/heads/main' }}", Workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void A_version_given_by_hand_releases_the_tip_and_none_the_newest_commit_whose_ci_required_passed()
    {
        Assert.Matches(@"(?s)if \(\$env:VERSION\) \{.*?return\s*\}\s*\./actions/_shared/Invoke-Standards\.ps1 release next --required-check ci-required", Workflow);
        Assert.Contains($"{Launcher} release create --version $env:VERSION --source $env:SOURCE --required-check ci-required", Workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Publish_builds_the_same_tree_from_the_same_source_and_gives_the_App_to_the_command_that_checks_it()
    {
        Assert.Contains("if: ${{ !inputs.dry-run && needs.prepare.outputs.release == 'true' }}", Workflow, StringComparison.Ordinal);
        Assert.Contains("APP_SLUG: ${{ steps.token.outputs.app-slug }}", Workflow, StringComparison.Ordinal);
        Assert.Matches(@"(?s)release create --version \$env:VERSION --source \$env:SOURCE\s+--expected-tree \$env:EXPECTED_TREE --publish --app \$env:APP_SLUG", Workflow);
    }

    [Fact]
    public void Only_publish_can_write_and_only_through_the_release_environments_App()
    {
        var prepare = Workflow[Workflow.IndexOf("\n  prepare:", StringComparison.Ordinal)..Workflow.IndexOf("\n  publish:", StringComparison.Ordinal)];
        var publish = Workflow[Workflow.IndexOf("\n  publish:", StringComparison.Ordinal)..];

        Assert.DoesNotContain("secrets.", prepare, StringComparison.Ordinal);
        Assert.Contains("\n    environment: release\n", publish, StringComparison.Ordinal);
        Assert.Contains("private-key: ${{ secrets.RELEASE_APP_PRIVATE_KEY }}", publish, StringComparison.Ordinal);
        // The workflow token only reads: permission-contents is the App's.
        Assert.DoesNotMatch(@"(?m)^\s+(?:contents|packages|workflows|actions|id-token): write", Workflow);
    }
}
