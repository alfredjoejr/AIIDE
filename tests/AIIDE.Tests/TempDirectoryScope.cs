namespace AIIDE.Tests;

internal sealed class TempDirectoryScope : IDisposable
{
    public string RootPath { get; } = Path.Combine(
        Path.GetTempPath(),
        $"aiide-test-{Guid.NewGuid():N}");

    public TempDirectoryScope()
    {
        Directory.CreateDirectory(RootPath);
    }

    public string SubPath(params string[] segments)
    {
        return Path.Combine([RootPath, .. segments]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup if SQLite or child handles linger briefly.
        }
    }
}
