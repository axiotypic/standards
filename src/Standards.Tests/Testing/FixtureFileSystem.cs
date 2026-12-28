namespace Standards.Tests.Testing;

internal static class FixtureFileSystem
{
    /// <summary>Makes a dot-prefixed fixture hidden on Windows, where the name alone does not hide it.</summary>
    public static void MarkHiddenOnWindows(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
    }
}
