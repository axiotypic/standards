using System.CommandLine;

namespace Standards.OwnRelease;

/// <summary>
/// <c>standards release</c>: this repository's own release, which the release workflow runs from
/// the commit it releases from, built from source. <c>next</c> chooses what a release given no
/// version releases (<see cref="NextRelease"/>), and <c>create</c> builds the release commit and tag and, with
/// <c>--publish</c>, pushes them and creates the GitHub release (<see cref="ReleaseBuilder"/>).
/// </summary>
internal static class ReleaseCommand
{
    public static Command Create(IProcessRunner processes, GitHubActions actions, Lazy<StandardsSettings> settings, TextWriter log) =>
        new("release", "This repository's release: choose it, and build and publish its commit and tag.")
        {
            CreateNext(processes, actions, settings, log),
            CreateBuild(processes, actions, settings, log),
        };

    private static Command CreateNext(IProcessRunner processes, GitHubActions actions, Lazy<StandardsSettings> settings, TextWriter log)
    {
        var repoRoot = RepoRoot();
        var branch = Branch();
        var requiredCheck = RequiredCheck("A check run, such as ci-required, whose latest run on a commit must have passed for it to be released. Read with gh, which takes its token from GH_TOKEN. Empty releases the newest commit.");
        var limit = new Option<int>("--limit")
        {
            Description = "How many of the newest commits since the previous release to consider, from 1 to 200.",
            DefaultValueFactory = _ => 50,
        };

        var command = new Command("next", "Chooses the newest commit since the last release whose required check passed, and the version its titles call for. Writes release, version, source, previous-tag, bump and reason.")
        {
            repoRoot, branch, requiredCheck, limit,
        };
        command.SetAction(parsed =>
        {
            new NextRelease(processes, actions, log).Choose(new NextRelease.Request(
                RepoRoot: parsed.GetValue(repoRoot) ?? ".",
                Branch: parsed.GetValue(branch) ?? "main",
                Repository: settings.Value.Repository,
                RequiredCheck: parsed.GetValue(requiredCheck) ?? string.Empty,
                Limit: parsed.GetValue(limit)));
            return 0;
        });
        return command;
    }

    private static Command CreateBuild(IProcessRunner processes, GitHubActions actions, Lazy<StandardsSettings> settings, TextWriter log)
    {
        var version = new Option<string>("--version")
        {
            Description = "The version to release, such as 0.2.0 or v0.2.0.",
            Required = true,
        };
        var source = new Option<string>("--source")
        {
            Description = "The main commit to release.",
            DefaultValueFactory = _ => "HEAD",
        };
        var repoRoot = RepoRoot();
        var branch = Branch();
        var requiredCheck = RequiredCheck("A check run, such as ci-required, whose latest run on the source commit must have succeeded. Read with gh, which takes its token from GH_TOKEN.");
        var expectedTree = new Option<string>("--expected-tree")
        {
            Description = "The tree ID an earlier run built. The release must build the same tree, and a tag that already points at a release commit of the same source with that tree counts as published.",
            DefaultValueFactory = _ => string.Empty,
        };
        var publish = new Option<bool>("--publish")
        {
            Description = "Push the tag to origin and create the GitHub release with gh. When RELEASE_TOKEN is set, git sends it as the credential for GITHUB_SERVER_URL.",
        };
        var app = new Option<string>("--app")
        {
            Description = "With --publish, the slug of the GitHub App whose token RELEASE_TOKEN is. It must be the release App standards.json names.",
            DefaultValueFactory = _ => string.Empty,
        };

        var command = new Command("create", "Builds the release commit, which pins this repository's self-references to the release's tag, and tags it; with --publish, pushes the tag and creates the GitHub release. Writes tag, version, source, commit, tree, previous-tag, prerelease and published.")
        {
            version, source, repoRoot, branch, requiredCheck, expectedTree, publish, app,
        };
        command.SetAction(parsed =>
        {
            new ReleaseBuilder(processes, actions, log).Build(new ReleaseBuilder.Request(
                Version: parsed.GetValue(version) ?? string.Empty,
                Source: parsed.GetValue(source) is { Length: > 0 } commit ? commit : "HEAD",
                RepoRoot: parsed.GetValue(repoRoot) ?? ".",
                Branch: parsed.GetValue(branch) ?? "main",
                Repository: settings.Value.Repository,
                RequiredCheck: parsed.GetValue(requiredCheck) ?? string.Empty,
                ExpectedTree: parsed.GetValue(expectedTree) ?? string.Empty,
                Publish: parsed.GetValue(publish),
                App: parsed.GetValue(app) ?? string.Empty,
                ReleaseApp: settings.Value.ReleaseApp));
            return 0;
        });
        return command;
    }

    private static Option<string> RepoRoot() => new("--repo-root")
    {
        Description = "A checkout of the repository released, with every tag and origin's branch. Defaults to the current directory.",
        DefaultValueFactory = _ => ".",
    };

    private static Option<string> Branch() => new("--branch")
    {
        Description = "The branch releases come from, as origin/<branch>.",
        DefaultValueFactory = _ => "main",
    };

    private static Option<string> RequiredCheck(string description) => new("--required-check")
    {
        Description = description,
        DefaultValueFactory = _ => string.Empty,
    };
}
