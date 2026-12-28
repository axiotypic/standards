using Standards.OwnRelease;

namespace Standards.Tests.OwnRelease;

/// <summary>
/// The self-reference convention a release relies on: <see cref="WorkflowReferences.Convert"/>
/// rewrites only this repository's <c>@main</c> references and keeps every other byte, and
/// <see cref="WorkflowReferences.Problems"/> finds misspelt, unpinned, missing and relative ones.
/// This repository's own files follow it.
/// </summary>
public sealed class WorkflowReferencesTests
{
    private const string Repository = "acme-org/standards";

    private static readonly string Text = string.Join(
        '\n',
        "jobs:",
        "  a:",
        "    uses: acme-org/standards/.github/workflows/x.yml@main",
        "    steps:",
        "      - uses: acme-org/standards/actions/setup-dotnet@main # note\r",
        "      - uses: \"acme-org/standards/actions/y@main\"",
        "      - uses: acme-org/standards-other/actions/y@main",
        "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1",
        "      # uses: acme-org/standards/actions/commented@main",
        "      - uses: ./actions/z",
        string.Empty);

    [Fact]
    public void Only_the_self_references_are_rewritten_keeping_quotes_comments_and_CRLF_and_the_rewrite_reverses_exactly()
    {
        var converted = WorkflowReferences.Convert(Text, "v1.2.3", Repository);

        var expected = Text
            .Replace("x.yml@main", "x.yml@v1.2.3", StringComparison.Ordinal)
            .Replace("setup-dotnet@main", "setup-dotnet@v1.2.3", StringComparison.Ordinal)
            .Replace("actions/y@main\"", "actions/y@v1.2.3\"", StringComparison.Ordinal);
        Assert.Equal(expected, converted);
        Assert.Equal(Text, WorkflowReferences.Convert(converted, "main", Repository, from: "v1.2.3"));
    }

    [Fact]
    public void The_repository_name_matches_in_any_case()
    {
        Assert.Equal("- uses: Acme-Org/Standards/actions/a@v1.0.0", WorkflowReferences.Convert("- uses: Acme-Org/Standards/actions/a@main", "v1.0.0", Repository));
    }

    [Theory]
    [InlineData("- uses: acme-org/standards/actions/a@v0.1.0", "uses '@v0.1.0', not '@main'")]
    [InlineData("- uses: acme-org/standards/actions/a@26e84eae3aa70fc21af882dc594462578d872899 # v0.1.0", "not '@main'")]
    [InlineData("- uses: acme-org/standards/actions/a@26e84eae3aa70fc21af882dc594462578d87289926e84eae3aa70fc21af882dc # v0.1.0", "not '@main'")]
    public void A_self_reference_pinned_to_a_tag_or_a_commit_is_refused(string text, string fragment)
    {
        var exception = Assert.Throws<ReleaseException>(() => WorkflowReferences.Convert(text, "v0.2.0", Repository));
        Assert.Contains(fragment, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Problems_flag_a_relative_action_reference_a_missing_action_a_misspelt_repository_and_an_unpinned_one_but_not_CIs_relative_ones()
    {
        using var folder = new TemporaryFolder();
        folder.Write("actions/a/action.yml", "runs:\n  using: composite\n  steps:\n    - uses: ./actions/b\n    - uses: acme-org/standards/actions/missing@main\n    - uses: Acme-Org/standards/actions/a@main\n");
        folder.Write(".github/workflows/shared.yml", "on:\n  workflow_call:\njobs:\n  a:\n    uses: acme-org/standards/.github/workflows/other.yml@v1.0.0\n");
        folder.Write(".github/workflows/other.yml", "on: push\njobs:\n  a:\n    steps:\n      - uses: ./actions/a\n");

        var problems = WorkflowReferences.Problems(folder.Path, Repository);

        Assert.Equal(4, problems.Count);
        Assert.Contains("actions/a/action.yml:4: './actions/b' resolves against the caller's checkout. Use 'acme-org/standards/<path>@main'.", problems);
        Assert.Contains("actions/a/action.yml:5: 'acme-org/standards/actions/missing@main' names no action or workflow in this repository.", problems);
        Assert.Contains("actions/a/action.yml:6: write 'Acme-Org/standards' as 'acme-org/standards'.", problems);
        Assert.Contains(".github/workflows/shared.yml:5: 'acme-org/standards/.github/workflows/other.yml@v1.0.0' must use '@main'. The release workflow pins it to the release's tag.", problems);
        Assert.DoesNotContain(problems, problem => problem.StartsWith(".github/workflows/other.yml:", StringComparison.Ordinal));
    }

    [Fact]
    public void The_files_rewritten_are_the_workflows_directly_under_github_workflows_and_each_actions_action_yml()
    {
        using var folder = new TemporaryFolder();
        folder.Write(".github/workflows/b.yaml", "on: push\n");
        folder.Write(".github/workflows/a.yml", "on: push\n");
        folder.Write(".github/workflows/nested/c.yml", "on: push\n");
        folder.Write(".github/workflows/notes.md", "notes\n");
        folder.Write("actions/x/action.yml", "runs: {}\n");
        folder.Write("actions/x/inner/action.yaml", "runs: {}\n");
        folder.Write("actions/x/other.yml", "runs: {}\n");

        Assert.Equal([".github/workflows/a.yml", ".github/workflows/b.yaml", "actions/x/action.yml", "actions/x/inner/action.yaml"], WorkflowReferences.Files(folder.Path));
    }

    [Fact]
    public void This_repository_follows_the_convention_and_every_file_rewrites_reversibly()
    {
        var root = RepositoryFiles.Root;
        var repository = StandardsSettings.Read(Path.Combine(root, "standards.json")).Repository;
        Assert.Empty(WorkflowReferences.Problems(root, repository));

        var files = WorkflowReferences.Files(root);
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var original = File.ReadAllText(Path.Combine(root, file));
            var rewritten = WorkflowReferences.Convert(original, "v9.9.9", repository);
            Assert.True(WorkflowReferences.Convert(rewritten, "main", repository, from: "v9.9.9") == original, $"{file} does not rewrite reversibly.");
            Assert.DoesNotMatch($@"(?im)^\s*(-\s+)?uses:\s*[""']?{repository}/\S*@main", rewritten);
        }
    }
}
