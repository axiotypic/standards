using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Standards;

/// <summary>
/// The GitHub REST API through <c>gh api</c>, which brings the job's authentication and follows
/// pages. Answers are read as typed JSON through a source-generated <see cref="JsonTypeInfo{T}"/>,
/// never by reflection, and every failure is a <see cref="GitHubException"/> that names the call.
/// </summary>
/// <remarks>
/// A path is relative to the API root, such as <c>repos/owner/name/pulls/1</c>, and may carry a
/// query. gh fills in <c>{owner}</c> and <c>{repo}</c> from the repository it runs in. A value from
/// an input that reaches a path is escaped by the caller, with <see cref="Uri.EscapeDataString(string)"/>.
/// </remarks>
internal sealed class GitHubCli
{
    private readonly IProcessRunner _processes;
    private readonly ProcessOptions? _options;

    /// <param name="processes">Runs <c>gh</c>.</param>
    /// <param name="token">
    /// A token for these calls alone, in place of the job's <c>GH_TOKEN</c>. Null uses the job's.
    /// </param>
    public GitHubCli(IProcessRunner processes, string? token = null)
    {
        if (token is { Length: 0 })
        {
            // An empty input would otherwise fall back to the job's token, with other permissions.
            throw new ArgumentException("The token is empty. Pass null to use the job's GH_TOKEN.", nameof(token));
        }

        _processes = processes;
        _options = token is null ? null : new ProcessOptions { Environment = new Dictionary<string, string?> { ["GH_TOKEN"] = token } };
    }

    /// <summary>
    /// Reads <paramref name="path"/>. <paramref name="jq"/>, when given, is a filter gh applies
    /// first, to keep a large answer, such as a comparison's, to the fields read. It must yield
    /// exactly one JSON object or array, such as <c>{status, ahead_by}</c>: gh prints a string a
    /// filter yields without quotes, and each of several results as a document of its own, and
    /// neither is read.
    /// </summary>
    public T Get<T>(string path, JsonTypeInfo<T> type, string? jq = null)
    {
        var call = $"gh api {path}";
        var result = Call(call, Arguments(path, jq));
        if (jq is not null && result.StandardOutput.TrimStart() is { Length: > 0 } text && text[0] is not ('{' or '['))
        {
            throw GitHubException.Unreadable(call, $"the filter {jq} must yield one JSON object or array", result);
        }

        return Read(call, result, type);
    }

    /// <summary>As <see cref="Get{T}"/>, but null when GitHub answers 404 Not Found.</summary>
    public T? TryGet<T>(string path, JsonTypeInfo<T> type, string? jq = null)
        where T : class
    {
        try
        {
            return Get(path, type, jq);
        }
        catch (GitHubException exception) when (exception.IsNotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads every page of <paramref name="path"/>, each as a <typeparamref name="TPage"/>, such as
    /// an object holding <c>workflow_runs</c>. Ask for <c>per_page=100</c> in the path to make the
    /// fewest calls.
    /// </summary>
    public IReadOnlyList<TPage> GetPages<TPage>(string path, JsonTypeInfo<TPage> page)
    {
        var call = $"gh api --paginate {path}";
        return ReadPages(call, Call(call, ["api", path, "--paginate", "--slurp"]))
            .Select(element => Read(call, element, page))
            .ToList();
    }

    /// <summary>
    /// Reads every page of <paramref name="path"/>, whose answer is a JSON array, such as a
    /// repository's releases, and returns the items of all of them in order.
    /// </summary>
    public IReadOnlyList<T> GetAll<T>(string path, JsonTypeInfo<T> item)
    {
        var call = $"gh api --paginate {path}";
        var items = new List<T>();
        foreach (var page in ReadPages(call, Call(call, ["api", path, "--paginate", "--slurp"])))
        {
            if (page.ValueKind != JsonValueKind.Array)
            {
                throw GitHubException.Unreadable(call, $"a page is a JSON {page.ValueKind}, not an array", null);
            }

            items.AddRange(page.EnumerateArray().Select(element => Read(call, element, item)));
        }

        return items;
    }

    /// <summary>Sends <paramref name="body"/> as JSON, and reads the answer.</summary>
    public TResponse Send<TBody, TResponse>(HttpMethod method, string path, TBody body, JsonTypeInfo<TBody> bodyType, JsonTypeInfo<TResponse> responseType)
    {
        var call = $"gh api --method {method.Method} {path}";
        return Read(call, Call(call, ["api", path, "--method", method.Method, "--input", "-"], JsonSerializer.Serialize(body, bodyType)), responseType);
    }

    /// <summary>Sends <paramref name="body"/> as JSON, and ignores any answer, as a dispatch has none.</summary>
    public void Send<TBody>(HttpMethod method, string path, TBody body, JsonTypeInfo<TBody> bodyType)
    {
        var call = $"gh api --method {method.Method} {path}";
        Call(call, ["api", path, "--method", method.Method, "--input", "-"], JsonSerializer.Serialize(body, bodyType));
    }

    /// <summary>Sends a request with no body, such as a <c>DELETE</c> or a re-run, and ignores any answer.</summary>
    public void Send(HttpMethod method, string path)
    {
        var call = $"gh api --method {method.Method} {path}";
        Call(call, ["api", path, "--method", method.Method]);
    }

    /// <summary>
    /// Runs any other gh command, such as <c>release view</c>, and returns its standard output.
    /// Prefer the API: a command's output is text for people, and may change. A failure names the
    /// command by its first two words alone, such as <c>gh release view</c>, since its other
    /// arguments may hold what should not be logged.
    /// </summary>
    public string Run(params string[] arguments)
    {
        var call = $"gh {string.Join(' ', arguments.Take(2).TakeWhile(argument => !argument.StartsWith('-')))}".TrimEnd();
        return Call(call, arguments).StandardOutput;
    }

    /// <summary>
    /// Writes the answer to <paramref name="path"/> to <paramref name="file"/> byte for byte, such as a
    /// package from a feed, which reading it as text would change.
    /// </summary>
    public void Download(string path, string file)
    {
        var call = $"gh api {path}";
        var options = (_options ?? new ProcessOptions()) with { StandardOutputFile = file };
        var result = _processes.Run("gh", ["api", path], options);
        if (!result.Succeeded)
        {
            throw GitHubException.Failed(call, result);
        }
    }

    private static string[] Arguments(string path, string? jq) => jq is null ? ["api", path] : ["api", path, "--jq", jq];

    private ProcessResult Call(string call, IReadOnlyList<string> arguments, string? input = null)
    {
        var options = input is null ? _options : (_options ?? new ProcessOptions()) with { StandardInput = input };
        var result = _processes.Run("gh", arguments, options);
        return result.Succeeded ? result : throw GitHubException.Failed(call, result);
    }

    private static T Read<T>(string call, ProcessResult result, JsonTypeInfo<T> type)
    {
        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            throw GitHubException.Unreadable(call, "it printed nothing", result);
        }

        try
        {
            return JsonSerializer.Deserialize(result.StandardOutput, type)
                ?? throw GitHubException.Unreadable(call, "it answered null", result);
        }
        catch (JsonException exception)
        {
            throw GitHubException.Unreadable(call, $"it is not a {type.Type.Name}: {exception.Message}", result, exception);
        }
    }

    private static T Read<T>(string call, JsonElement element, JsonTypeInfo<T> type)
    {
        try
        {
            return element.Deserialize(type)
                ?? throw GitHubException.Unreadable(call, "an item is null", null);
        }
        catch (JsonException exception)
        {
            throw GitHubException.Unreadable(call, $"an item is not a {type.Type.Name}: {exception.Message}", null, exception);
        }
    }

    /// <summary>The pages <c>--slurp</c> printed, as one JSON array.</summary>
    private static List<JsonElement> ReadPages(string call, ProcessResult result)
    {
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw GitHubException.Unreadable(call, "it is not an array of pages", result);
            }

            // Cloned, so the elements outlive the document.
            return document.RootElement.EnumerateArray().Select(page => page.Clone()).ToList();
        }
        catch (JsonException exception)
        {
            throw GitHubException.Unreadable(call, $"it is not JSON: {exception.Message}", result, exception);
        }
    }
}

/// <summary>
/// A <c>gh</c> call that failed, or whose answer could not be read. <see cref="Exception.Message"/>
/// names the call and quotes gh, such as
/// <c>gh api repos/o/r/pulls/9 failed with exit code 1: gh: Not Found (HTTP 404)</c>.
/// </summary>
internal sealed partial class GitHubException : ToolException
{
    private GitHubException(string message, string call, ProcessResult result, Exception? innerException)
        : base(message, result, innerException)
    {
        Call = call;
        var status = HttpStatus().Match(result.StandardError);
        StatusCode = status.Success ? int.Parse(status.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// The call, as <c>gh api [--method M] path</c>, or a command's first two words, such as
    /// <c>gh release view</c>. It holds no body, filter or token.
    /// </summary>
    public string Call { get; }

    /// <summary>The HTTP status GitHub answered, which gh prints as <c>(HTTP 404)</c>, or null if it printed none.</summary>
    public int? StatusCode { get; }

    public bool IsNotFound => StatusCode == 404;

    internal static GitHubException Failed(string call, ProcessResult result) =>
        new(Describe(call, result), call, result, null);

    internal static GitHubException Unreadable(string call, string problem, ProcessResult? result, Exception? innerException = null) =>
        new($"{call} answered what could not be read: {problem}.", call, result ?? new ProcessResult(0, string.Empty, string.Empty), innerException);

    [GeneratedRegex(@"\(HTTP (\d{3})\)")]
    private static partial Regex HttpStatus();
}
