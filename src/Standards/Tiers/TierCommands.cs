using System.CommandLine;

namespace Standards.Tiers;

/// <summary>
/// The commands that copy tiers of standards into a repository and check the copies.
/// <c>check-pins</c> and <c>check</c> are what <c>actions/check-agent-standards</c> runs in every
/// repository's CI. <c>targets</c>, <c>sync</c>, <c>raise-pins</c> and <c>publish</c> are the steps of
/// a sync, which an organisation runs from a repository of its own.
/// </summary>
internal static class TierCommands
{
    public static IEnumerable<Command> Create(IProcessRunner processes, GitHubActions actions, Lazy<StandardsSettings> settings, TextWriter log) =>
    [
        CheckPins(actions, settings, log),
        Check(actions, log),
        Sync(actions, log),
        RaisePins(actions, settings, log),
        Targets(actions, settings, log),
        Publish(processes, actions, settings, log),
    ];

    private static Command CheckPins(GitHubActions actions, Lazy<StandardsSettings> settings, TextWriter log)
    {
        var targetRoot = TargetRoot();
        var actionRef = new Option<string>("--action-ref")
        {
            Description = "The ref the caller ran the action at, github.action_ref. Empty or a tag falls back to the ref in --action-path.",
            DefaultValueFactory = _ => string.Empty,
        };
        var actionPath = new Option<string>("--action-path")
        {
            Description = "The action's folder, github.action_path. Defaults to GITHUB_ACTION_PATH.",
            DefaultValueFactory = _ => actions.Variable("GITHUB_ACTION_PATH"),
        };
        var manifest = new Option<string>("--manifest")
        {
            Description = "The release's record. Defaults to eng/data/release.json two folders above --action-path.",
            DefaultValueFactory = _ => string.Empty,
        };
        var command = new Command(
            "check-pins",
            "Fails a uses: line that pins the settings' repository at anything but a release's commit, with that release's tag in its comment.")
        {
            targetRoot, actionRef, actionPath, manifest,
        };
        command.SetAction(parsed => Guard(actions, "check-pins", () =>
        {
            var path = parsed.GetValue(actionPath) ?? string.Empty;
            if (path.Length == 0 && parsed.GetResult(actionPath) is { Implicit: false })
            {
                // Without it there is no release to read, and the check would pass with nothing checked.
                throw new AgentStandardsException("--action-path is empty. Give it github.action_path.");
            }

            var record = parsed.GetValue(manifest) is { Length: > 0 } given ? given
                : path.Length > 0 ? Path.Combine(path, "../../eng/data/release.json")
                : string.Empty;
            var repository = settings.Value.Repository;
            var result = ReleasePinCheck.Run(parsed.GetValue(targetRoot)!, parsed.GetValue(actionRef) ?? string.Empty, path, record, repository, actions, log);
            return result.Passed ? 0 : throw new AgentStandardsException(ReleasePinCheck.Summary(result, repository));
        }));
        return command;
    }

    private static Command Check(GitHubActions actions, TextWriter log)
    {
        var targetRoot = TargetRoot();
        var command = new Command(
            "check",
            "Fails when a tier of agent standards copied into the repository has been edited in place, or is not the version the repository pins.")
        {
            targetRoot,
        };
        command.SetAction(parsed => Guard(actions, "check", () =>
        {
            var result = StandardsCheck.Run(parsed.GetValue(targetRoot)!);
            foreach (var pass in result.Passes)
            {
                log.WriteLine($"PASS: {pass}");
            }

            foreach (var failure in result.Failures)
            {
                log.WriteLine($"FAIL: {failure}");
            }

            return result.Passed ? 0 : throw new AgentStandardsException(StandardsCheck.Summary(result));
        }));
        return command;
    }

    private static Command Sync(GitHubActions actions, TextWriter log)
    {
        var sourceRoot = new Option<string>("--source-root")
        {
            Description = "The tier's source folder, holding tier.json: a folder of standards in a checkout of this repository, or a package laid out the same way.",
            Required = true,
        };
        var targetRoot = new Option<string>("--target-root")
        {
            Description = "The root of the repository checkout to update.",
            Required = true,
        };
        var version = new Option<string>("--version")
        {
            Description = "The version of the tier: this repository's release, such as v1.0.0, or a package's version such as 2026.183.4.",
            Required = true,
        };
        var skills = new Option<string[]>("--skills")
        {
            Description = "The skills to copy, separated by spaces. Empty copies the tier's skills, with the optional ones the repository asks for.",
            AllowMultipleArgumentsPerToken = true,
            DefaultValueFactory = _ => [],
        };
        var insertBlock = new Option<bool>("--insert-block")
        {
            Description = "Insert the tier's block where AGENTS.md, or a shared file the tier keeps a block in, has none yet. Used once, when a repository adopts the tier or takes the block.",
        };
        var replaces = new Option<string>("--replaces")
        {
            Description = "The source, as owner/name, that the repository's copies of this tier came from before the tier moved. The sync takes over what that source's tier of the same name copied. A repository with none is synced as usual.",
            DefaultValueFactory = _ => string.Empty,
        };
        var command = new Command("sync", "Copies one tier of agent standards into a repository checkout, and records it in docs/agents/synced.json.")
        {
            sourceRoot, targetRoot, version, skills, insertBlock, replaces,
        };
        command.SetAction(parsed => Guard(actions, "sync", () =>
        {
            var names = (parsed.GetValue(skills) ?? [])
                .SelectMany(value => value.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
                .ToList();
            TierSync.Run(new TierSyncRequest(parsed.GetValue(sourceRoot)!, parsed.GetValue(targetRoot)!, parsed.GetValue(version)!, names, parsed.GetValue(insertBlock), parsed.GetValue(replaces) ?? string.Empty), log);
            return 0;
        }));
        return command;
    }

    private static Command RaisePins(GitHubActions actions, Lazy<StandardsSettings> settings, TextWriter log)
    {
        var targetRoot = TargetRoot();
        var version = new Option<string>("--version") { Description = "The release to pin, such as v1.2.3.", Required = true };
        var commit = new Option<string>("--commit") { Description = "The release's full commit ID.", Required = true };
        var command = new Command("raise-pins", "Moves every uses: line of this repository under .github, pinned at a commit and labelled with a release, to another release.")
        {
            targetRoot, version, commit,
        };
        command.SetAction(parsed => Guard(actions, "raise-pins", () =>
        {
            var repository = settings.Value.Repository;
            var raised = TierPins.Raise(parsed.GetValue(targetRoot)!, repository, parsed.GetValue(version)!, parsed.GetValue(commit)!);
            log.WriteLine($"Raised {repository} pins to {parsed.GetValue(version)} ({parsed.GetValue(commit)}) in {raised.Count} files.");
            return 0;
        }));
        return command;
    }

    private static Command Targets(GitHubActions actions, Lazy<StandardsSettings> settings, TextWriter log)
    {
        var targetsPath = new Option<string>("--targets-path") { Description = "The JSON file that lists the repositories, and the tiers each takes.", Required = true };
        var repositories = new Option<string>("--repositories")
        {
            Description = "Comma-separated owner/name values to keep. Empty keeps every target.",
            DefaultValueFactory = _ => string.Empty,
        };
        var command = new Command("targets", "Lists the repositories a sync updates, as the step output targets, a JSON matrix.")
        {
            targetsPath, repositories,
        };
        command.SetAction(parsed => Guard(actions, "targets", () =>
        {
            var json = SyncTargets.Read(parsed.GetValue(targetsPath)!, parsed.GetValue(repositories) ?? string.Empty, settings.Value, log);
            actions.SetOutput("targets", json);
            log.WriteLine(json);
            return 0;
        }));
        return command;
    }

    private static Command Publish(IProcessRunner processes, GitHubActions actions, Lazy<StandardsSettings> settings, TextWriter log)
    {
        var targetRoot = new Option<string>("--target-root") { Description = "The target repository checkout, with credentials that can push.", Required = true };
        var repository = new Option<string>("--repository") { Description = "The target, as owner/name.", Required = true };
        var baseBranch = new Option<string>("--base") { Description = "The branch the pull request targets.", Required = true };
        var version = new Option<string>("--version") { Description = "The release copied, such as v1.0.0.", Required = true };
        var author = new Option<string>("--author") { Description = "The commit author's name, such as the GitHub App's bot user.", Required = true };
        var sourceRepository = new Option<string>("--source-repository")
        {
            Description = "A checkout of this repository with both releases' history. Without it, every change counts.",
            DefaultValueFactory = _ => string.Empty,
        };
        var otherSource = new Option<string[]>("--other-source")
        {
            Description = "Another repository whose standards the sync copied and whose pins it raised, as owner/name=<checkout with both releases' history>. Can be given more than once, and needs --source-repository.",
            DefaultValueFactory = _ => [],
        };
        var dryRun = new Option<string>("--dry-run")
        {
            Description = "'true' reports the changes without committing, pushing or opening a pull request.",
            DefaultValueFactory = _ => "false",
        };
        dryRun.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<string>() is { } value && value is not ("true" or "false"))
            {
                result.AddError($"--dry-run must be 'true' or 'false', not '{value}'.");
            }
        });
        var command = new Command("publish", "Commits a sync's changes in the target checkout and opens or updates its draft pull request, unless they are only the release's labels.")
        {
            targetRoot, repository, baseBranch, version, author, sourceRepository, otherSource, dryRun,
        };
        command.SetAction(parsed => Guard(actions, "publish", () =>
        {
            SyncPublish.Run(
                processes,
                actions,
                settings.Value,
                log,
                Path.GetFullPath(parsed.GetValue(targetRoot)!),
                parsed.GetValue(repository)!,
                parsed.GetValue(baseBranch)!,
                parsed.GetValue(version)!,
                parsed.GetValue(author)!,
                Sources(settings.Value.Repository, parsed.GetValue(sourceRepository) ?? string.Empty, parsed.GetValue(otherSource) ?? []),
                parsed.GetValue(dryRun) == "true");
            return 0;
        }));
        return command;
    }

    /// <summary>The settings' own repository with its checkout, then each other given as <c>owner/name=path</c>. None when the first has no checkout.</summary>
    private static List<SyncSource> Sources(string repository, string checkout, string[] others)
    {
        if (checkout.Length == 0)
        {
            return others.Length == 0 ? [] : throw new AgentStandardsException("--other-source needs --source-repository, or every change counts whatever it names.");
        }

        List<SyncSource> sources = [new(repository, Path.GetFullPath(checkout))];
        foreach (var other in others)
        {
            var parts = other.Split('=', 2);
            if (parts.Length != 2 || parts[1].Length == 0 || !StandardsSettings.RepositoryName().IsMatch(parts[0]))
            {
                throw new AgentStandardsException($"--other-source '{other}' is not owner/name=<checkout>.");
            }

            if (sources.Any(source => string.Equals(source.Repository, parts[0], StringComparison.OrdinalIgnoreCase)))
            {
                throw new AgentStandardsException($"--other-source names {parts[0]} twice, or the repository of the settings.");
            }

            sources.Add(new(parts[0], Path.GetFullPath(parts[1])));
        }

        return sources;
    }

    private static Option<string> TargetRoot() => new("--target-root")
    {
        Description = "The repository checkout. Defaults to the current directory.",
        DefaultValueFactory = _ => ".",
    };

    /// <summary>An expected failure, such as an edited copy, as one error annotation and a failed step, with no stack trace.</summary>
    private static int Guard(GitHubActions actions, string name, Func<int> run)
    {
        try
        {
            return run();
        }
        catch (AgentStandardsException exception)
        {
            actions.Error(exception.Message, title: $"standards {name} failed");
            return 1;
        }
    }
}
