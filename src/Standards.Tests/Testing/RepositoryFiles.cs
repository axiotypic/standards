namespace Standards.Tests.Testing;

/// <summary>
/// Files of this repository that the tests read. The tests run from a build under <c>src</c>, so
/// the repository is the first folder above it that holds the tool's project.
/// </summary>
internal static class RepositoryFiles
{
    private static readonly Lazy<string> RootFolder = new(() =>
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "Standards", "Standards.csproj")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No folder above {AppContext.BaseDirectory} holds src/Standards/Standards.csproj.");
    });

    /// <summary>The repository's root.</summary>
    public static string Root => RootFolder.Value;

    /// <summary>The tests' fixtures, tests/fixtures.</summary>
    public static string Fixtures => Path.Combine(Root, "tests", "fixtures");

    /// <summary>The settings the tests run with, of the made-up organisation acme-org.</summary>
    public static string Settings => Path.Combine(Fixtures, "standards.json");
}

/// <summary>A folder in the temporary directory, deleted with it.</summary>
internal sealed class TemporaryFolder : IDisposable
{
    public TemporaryFolder()
    {
        Directory.CreateDirectory(Path);
    }

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"standards-tests.{Guid.NewGuid():N}");

    /// <summary>A path in the folder.</summary>
    public string this[string relative] => System.IO.Path.Combine(Path, relative);

    /// <summary>Writes <paramref name="text"/> to a file in the folder, creating its folders, and returns its path.</summary>
    public string Write(string relative, string text)
    {
        var path = this[relative];
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A folder left in the temporary directory fails no test.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
