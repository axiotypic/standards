using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Standards;

/// <summary>What a finished process left: its exit code and everything it wrote.</summary>
internal sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>Both streams, for a log: standard output first, without trailing line breaks.</summary>
    public string Text => string.Join('\n', new[] { StandardOutput, StandardError }
        .Select(text => text.TrimEnd('\r', '\n'))
        .Where(text => text.Length > 0));
}

/// <summary>What a tool is given besides its arguments.</summary>
internal sealed record ProcessOptions
{
    /// <summary>Text written to the tool's standard input, which is otherwise closed at once.</summary>
    public string? StandardInput { get; init; }

    /// <summary>
    /// Variables set for this process alone, over the ones it inherits. A null value removes one.
    /// This is how a secret, such as a token, reaches one tool without reaching any other.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; init; }

    /// <summary>
    /// A file the tool's standard output is written to, byte for byte, in place of
    /// <see cref="ProcessResult.StandardOutput"/>, which is then empty. For output that is not text,
    /// such as a package or a file at a commit, which reading it as UTF-8 would change.
    /// </summary>
    public string? StandardOutputFile { get; init; }

    /// <summary>The folder the tool runs in, such as a solution's, whose global.json then applies. Null is the current one.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Where each line the tool writes, to either stream, is copied as it arrives, without its line
    /// break; the result still holds the streams exactly. A long build's log then shows while it
    /// runs, and survives a job that is cancelled before it ends. A writer that fails is dropped,
    /// and the tool's output is still read.
    /// </summary>
    public TextWriter? Echo { get; init; }

    /// <summary>
    /// The tool writes straight to this process's own standard output and error, and the result's
    /// streams are empty. For a run as long as a test suite: its log shows while it runs, and a
    /// process it leaves behind, such as a server it started, cannot hold the result open by
    /// holding a pipe. Not with <see cref="Echo"/>, which copies a stream this leaves uncaptured.
    /// </summary>
    public bool InheritOutput { get; init; }

    /// <summary>
    /// Stops the tool, and every process it started, when cancelled, after which
    /// <see cref="IProcessRunner.Run"/> throws <see cref="OperationCanceledException"/>: a
    /// <see cref="ToolNotStoppedException"/> when the tool could not be stopped. A cancelled run
    /// waits a bounded time for the tool to end and its streams to close, since a process it
    /// started that outlives it, outside its tree, can hold them open.
    /// </summary>
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Runs the tools a command needs, such as <c>gh</c> and <c>git</c>. Commands take this rather than
/// starting processes themselves, so a test answers for a tool without one being installed.
/// </summary>
internal interface IProcessRunner
{
    /// <summary>
    /// Runs <paramref name="fileName"/> to its end. A non-zero exit code is a result, not an
    /// exception; a tool that cannot be started throws.
    /// </summary>
    ProcessResult Run(string fileName, IReadOnlyList<string> arguments, ProcessOptions? options = null);
}

/// <param name="stopWait">
/// How long a cancelled run waits for its tool to end and its streams to close. Ten seconds unless
/// a test asks for less.
/// </param>
internal sealed class SystemProcessRunner(TimeSpan? stopWait = null) : IProcessRunner
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly TimeSpan _stopWait = stopWait ?? TimeSpan.FromSeconds(10);

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, ProcessOptions? options = null)
    {
        // InheritOutput and Echo are exclusive: an inherited stream is never read, so there is
        // nothing to echo.
        var capture = options?.InheritOutput != true;
        if (!capture && options?.Echo is not null)
        {
            throw new ArgumentException("A tool that inherits the output has nothing to echo: give InheritOutput or Echo, not both.", nameof(options));
        }

        if (!capture && options?.StandardOutputFile is not null)
        {
            throw new ArgumentException("A tool that inherits the output writes nothing to a file: give InheritOutput or StandardOutputFile, not both.", nameof(options));
        }

        var start = new ProcessStartInfo(Resolve(fileName, options?.Environment))
        {
            RedirectStandardOutput = capture,
            RedirectStandardError = capture,
            RedirectStandardInput = true,
            UseShellExecute = false,
            StandardInputEncoding = Utf8,
        };
        if (capture)
        {
            // gh and git read and write UTF-8, whatever code page a Windows console has.
            start.StandardOutputEncoding = Utf8;
            start.StandardErrorEncoding = Utf8;
        }

        foreach (var argument in arguments)
        {
            // Each argument reaches the tool as given: nothing is quoted, joined or split again.
            start.ArgumentList.Add(argument);
        }

        if (options?.Environment is { } environment)
        {
            foreach (var (name, value) in environment)
            {
                if (value is null)
                {
                    start.Environment.Remove(name);
                }
                else
                {
                    start.Environment[name] = value;
                }
            }
        }

        if (options?.WorkingDirectory is { } directory)
        {
            start.WorkingDirectory = directory;
        }

        var cancellation = options?.Cancellation ?? CancellationToken.None;
        cancellation.ThrowIfCancellationRequested();
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"{fileName} did not start.");
        Exception? stopFailure = null;
        using var stop = cancellation.Register(() => stopFailure = Stop(process));

        // Read both streams while the process runs: one that fills its pipe would otherwise wait
        // for a reader that is waiting for the other. They are read before any input is written,
        // for the same reason.
        var echo = options?.Echo;
        var output = !capture
            ? Task.FromResult(string.Empty)
            : options?.StandardOutputFile is { } file
                ? CopyToFile(process.StandardOutput.BaseStream, file)
                : echo is null ? process.StandardOutput.ReadToEndAsync() : ReadEchoing(process.StandardOutput, echo);
        var error = !capture ? Task.FromResult(string.Empty) : echo is null ? process.StandardError.ReadToEndAsync() : ReadEchoing(process.StandardError, echo);
        try
        {
            if (options?.StandardInput is { } input)
            {
                process.StandardInput.Write(input);
            }

            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The tool ended without reading all of its input, so the pipe broke. What it left,
            // its exit code and what it said, is the answer.
        }

        try
        {
            process.WaitForExitAsync(cancellation).GetAwaiter().GetResult();
            Task.WhenAll(output, error).WaitAsync(cancellation).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The registration has stopped the tree. A process that left it, re-parented, can
            // still hold a pipe, so neither the exit nor the streams are waited for without end.
            process.WaitForExit(_stopWait);
            try
            {
                Task.WhenAll(output, error).Wait(_stopWait);
            }
            catch (AggregateException)
            {
                // A stream that failed to read says nothing about a run that was stopped.
            }
            throw stopFailure is { } failure
                ? new ToolNotStoppedException($"{fileName} was cancelled, but could not be stopped: {failure.Message}", failure, cancellation)
                : new OperationCanceledException($"{fileName} was cancelled and stopped.", cancellation);
        }

        return new ProcessResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    /// <summary>
    /// The tool <paramref name="fileName"/> names: itself when it is a path, or else the first
    /// executable of that name in a fully qualified folder of PATH, the options' PATH when they set
    /// one. Never the current directory, nor this program's own folder, which .NET would search
    /// first: a checkout a command runs in, such as one an agent changed, could otherwise plant a
    /// <c>git</c> or <c>gh</c> that runs with the job's token. A relative PATH entry, such as
    /// <c>.</c>, is the current directory too, and is skipped; a quoted one is unquoted. On Windows,
    /// a name without an extension is tried with PATHEXT's <c>.com</c> and <c>.exe</c> alone, never
    /// <c>.cmd</c> or <c>.bat</c>, which cmd.exe would run with its own reading of the arguments.
    /// </summary>
    /// <exception cref="ToolNotFoundException">No folder of PATH has the tool.</exception>
    internal static string Resolve(string fileName, IReadOnlyDictionary<string, string?>? environment = null) =>
        Resolve(fileName, environment, OperatingSystem.IsWindows());

    /// <inheritdoc cref="Resolve(string, IReadOnlyDictionary{string, string?}?)"/>
    /// <param name="windows">Whether to resolve as Windows does, for a test on another system.</param>
    internal static string Resolve(string fileName, IReadOnlyDictionary<string, string?>? environment, bool windows)
    {
        if (fileName.Length == 0 || Path.IsPathRooted(fileName) || fileName.Contains('/', StringComparison.Ordinal)
            || (windows && (fileName.Contains('\\', StringComparison.Ordinal) || fileName.Contains(':', StringComparison.Ordinal))))
        {
            return fileName;
        }

        string? Variable(string name) =>
            environment is not null && environment.TryGetValue(name, out var set) ? set : Environment.GetEnvironmentVariable(name);

        string[] extensions = [string.Empty];
        if (windows && !Path.HasExtension(fileName))
        {
            extensions = [.. (Variable("PATHEXT") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(extension => extension.ToLowerInvariant())
                .Where(extension => extension is ".com" or ".exe")];
            if (extensions.Length == 0)
            {
                extensions = [".com", ".exe"];
            }
        }

        foreach (var entry in (Variable("PATH") ?? string.Empty).Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = entry.Trim().Trim('"');
            if (folder.Length == 0 || !Path.IsPathFullyQualified(folder))
            {
                continue;
            }

            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(folder, fileName + extension);
                if (File.Exists(candidate) && (windows || OperatingSystem.IsWindows() || (File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                {
                    return candidate;
                }
            }
        }

        throw new ToolNotFoundException(fileName);
    }

    /// <summary>Copies a stream to a new file, and answers an empty standard output.</summary>
    private static async Task<string> CopyToFile(Stream stream, string path)
    {
        try
        {
            await using var file = File.Create(path);
            await stream.CopyToAsync(file).ConfigureAwait(false);
            return string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The producer may still be writing. Drain its pipe so it can exit and the caller
            // receives the file error even when the output exceeds the pipe's capacity.
            await stream.CopyToAsync(Stream.Null).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Ends the process and everything it started, unless it has ended already. Returns why it
    /// could not, such as a child that runs as another user, rather than throw from a cancellation.
    /// </summary>
    private static Exception? Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            return null;
        }
        catch (InvalidOperationException)
        {
            // It ended first.
            return null;
        }
        catch (Exception exception) when (exception is AggregateException or Win32Exception or NotSupportedException)
        {
            return exception;
        }
    }

    /// <summary>
    /// Reads a stream to its end, keeping its text exactly, and copies each line to
    /// <paramref name="echo"/> as it completes, without its line break. A writer that fails, such
    /// as a log whose pipe has closed, is no longer written to, but the stream is still read to its
    /// end, so the tool never waits on a full pipe.
    /// </summary>
    private static async Task<string> ReadEchoing(StreamReader reader, TextWriter echo)
    {
        var text = new StringBuilder();
        var line = new StringBuilder();
        var buffer = new char[4096];
        var echoing = true;

        void Echo()
        {
            if (echoing)
            {
                var content = line.Length > 0 && line[^1] == '\r' ? line.ToString(0, line.Length - 1) : line.ToString();
                try
                {
                    // Both streams echo to one writer, which need not be safe for two threads.
                    lock (echo)
                    {
                        echo.WriteLine(content);
                    }
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    echoing = false;
                }
            }

            line.Clear();
        }

        int read;
        while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            text.Append(buffer, 0, read);
            foreach (var character in buffer.AsSpan(0, read))
            {
                if (character == '\n')
                {
                    Echo();
                }
                else
                {
                    line.Append(character);
                }
            }
        }

        if (line.Length > 0)
        {
            Echo();
        }

        return text.ToString();
    }
}

/// <summary>
/// A tool that no folder of PATH has. A <see cref="Win32Exception"/>, as .NET's own failure to
/// start a missing tool is, so a command that answers for a missing tool still does.
/// </summary>
internal sealed class ToolNotFoundException(string fileName)
    : Win32Exception(2, $"{fileName} is not on PATH. A tool is run only from a folder PATH names, never from the current directory.");

/// <summary>
/// A run that was cancelled whose tool, or a process it started, could not be stopped and may
/// still be running. The message says why.
/// </summary>
internal sealed class ToolNotStoppedException(string message, Exception innerException, CancellationToken token)
    : OperationCanceledException(message, innerException, token);

/// <summary>
/// A tool that ran and failed, or answered what could not be read. The message names the call and
/// quotes what the tool said. The CLI turns one that no command handles into an error annotation
/// and a failed step.
/// </summary>
internal class ToolException : Exception
{
    public ToolException(string message, ProcessResult result)
        : base(message)
    {
        Result = result;
    }

    public ToolException(string message, ProcessResult result, Exception? innerException)
        : base(message, innerException)
    {
        Result = result;
    }

    /// <summary>What the tool left.</summary>
    public ProcessResult Result { get; }

    /// <summary>The message for a failed call: the call, its exit code and what the tool said.</summary>
    protected static string Describe(string call, ProcessResult result) =>
        result.StandardError.Trim() is { Length: > 0 } error
            ? $"{call} failed with exit code {result.ExitCode}: {error}"
            : result.Text is { Length: > 0 } text
                ? $"{call} failed with exit code {result.ExitCode}: {text}"
                : $"{call} failed with exit code {result.ExitCode}.";
}
