using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Standards;

/// <summary>What an organisation that carries the standards to its repositories sets for its sync.</summary>
/// <param name="Owners">The owners whose repositories the sync may write to.</param>
/// <param name="Branch">The branch it pushes in each target.</param>
/// <param name="Title">Its pull requests' title, with <c>{version}</c> where the release goes.</param>
internal sealed record SyncSettings(IReadOnlyList<string> Owners, string Branch, string Title)
{
    /// <summary>Whether <paramref name="repository"/> is one the sync may write to.</summary>
    public bool Owns(string repository) =>
        StandardsSettings.RepositoryName().IsMatch(repository) && Owners.Contains(repository.Split('/')[0], StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The values that belong to the repository this tool runs for, from its <c>standards.json</c>.
/// </summary>
/// <remarks>
/// The tool is the same code for each organisation that runs it, so it holds none of their names. No
/// value has a default, and a file that lacks one, or has one this tool does not know, is refused:
/// a gap in one organisation's settings then stops the tool rather than acting on another's
/// repositories. Only a repository that runs a sync has the <c>sync</c> section. The markers in a
/// repository's copies are not here: they name the tier's own source, which its tier.json gives.
/// </remarks>
/// <param name="Repository">The repository whose releases are pinned, checked and made, as owner/name.</param>
/// <param name="ReleaseApp">The slug of the GitHub App that creates its release tags.</param>
/// <param name="SyncOrNone">Its sync's settings, or null when it runs none.</param>
internal sealed partial record StandardsSettings(string Repository, string ReleaseApp, SyncSettings? SyncOrNone)
{
    private string File { get; init; } = string.Empty;

    /// <summary>The sync's settings. Throws a <see cref="CommandException"/> in a repository that runs no sync.</summary>
    public SyncSettings Sync => SyncOrNone
        ?? throw new CommandException($"{File} has no sync section, so {Repository} runs no sync. A repository that does names its own settings with --settings.");

    /// <summary>The variable that names the settings file. The launcher sets it to the one beside the action.</summary>
    public const string PathVariable = "STANDARDS_SETTINGS";

    /// <summary>The settings format this tool reads.</summary>
    public const string Format = "standards/1";

    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    /// <summary>Reads the file <see cref="PathVariable"/> names. Throws a <see cref="CommandException"/> when there is none, or it is not complete.</summary>
    public static StandardsSettings Read(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            throw new CommandException($"{PathVariable} is not set, so it is not known which repository this is for. Run the tool through actions/_shared/Invoke-Standards.ps1, which sets it to the standards.json beside it, or name a file with --settings.");
        }

        if (!System.IO.File.Exists(path))
        {
            throw new CommandException($"The settings file {path} does not exist.");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(System.IO.File.ReadAllText(path), documentOptions: Strict);
        }
        catch (JsonException exception)
        {
            throw new CommandException($"{path} is not valid JSON: {exception.Message}", exception);
        }

        var root = new Section(path, string.Empty, node);
        if (root.Text("format") is var format && format != Format)
        {
            throw new CommandException($"{path} is in format '{format}'; this tool reads {Format}.");
        }

        var release = root.Part("release");
        var sync = root.Has("sync") ? root.Part("sync") : null;
        var settings = new StandardsSettings(
            root.Text("repository", RepositoryName(), "owner/name"),
            release.Text("app", OwnerName(), "a GitHub App's slug"),
            sync is null ? null : new SyncSettings(
                sync.List("owners", OwnerName(), "an owner's name"),
                sync.Text("branch", BranchName(), "a branch name"),
                sync.Text("title", Title(), "one line that holds {version} once")))
        {
            File = path,
        };
        foreach (var section in new[] { root, release, sync })
        {
            section?.RefuseUnknown();
        }

        return settings;
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9._-]+\z")]
    internal static partial Regex RepositoryName();

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\z")]
    private static partial Regex OwnerName();

    [GeneratedRegex(@"^(?!.*\.\.)[A-Za-z0-9_][A-Za-z0-9._-]*(?:/[A-Za-z0-9_][A-Za-z0-9._-]*)*\z")]
    private static partial Regex BranchName();

    [GeneratedRegex(@"^(?!.*\{version\}.*\{version\})[^\r\n]*\{version\}[^\r\n]*\z")]
    private static partial Regex Title();

    /// <summary>One object of the file, which names a missing, wrong or unknown value by its path.</summary>
    private sealed class Section
    {
        private readonly string _file;
        private readonly string _name;
        private readonly JsonObject _values;
        private readonly HashSet<string> _read = new(StringComparer.Ordinal);

        public Section(string file, string name, JsonNode? node)
        {
            _file = file;
            _name = name;
            _values = node as JsonObject
                ?? throw new CommandException(name.Length > 0 ? $"{file}'s {name} is not an object." : $"{file} is not a JSON object.");
        }

        public bool Has(string key) => _values.ContainsKey(key);

        public Section Part(string key) => new(_file, Path(key), Value(key));

        public string Text(string key) => TextOf(Value(key), Path(key));

        public string Text(string key, Regex pattern, string what) => Checked(Text(key), Path(key), pattern, what);

        public List<string> List(string key, Regex pattern, string what)
        {
            var path = Path(key);
            return Value(key) is JsonArray { Count: > 0 } items
                ? items.Select(item => Checked(TextOf(item, path), path, pattern, what)).ToList()
                : throw new CommandException($"{_file}'s {path} must list at least one value.");
        }

        public void RefuseUnknown()
        {
            foreach (var (key, _) in _values)
            {
                if (!_read.Contains(key))
                {
                    throw new CommandException($"{_file} has an unknown value, {Path(key)}.");
                }
            }
        }

        private JsonNode Value(string key)
        {
            _read.Add(key);
            return _values.TryGetPropertyValue(key, out var value) && value is not null
                ? value
                : throw new CommandException($"{_file} has no {Path(key)}. It has no default: set this repository's value.");
        }

        private string TextOf(JsonNode? node, string path) =>
            node is JsonValue value && value.GetValueKind() == JsonValueKind.String
                ? value.GetValue<string>()
                : throw new CommandException($"{_file}'s {path} is not text.");

        private string Checked(string text, string path, Regex pattern, string what) =>
            pattern.IsMatch(text) ? text : throw new CommandException($"{_file}'s {path}, '{text}', is not {what}.");

        private string Path(string key) => _name.Length > 0 ? $"{_name}.{key}" : key;
    }
}
