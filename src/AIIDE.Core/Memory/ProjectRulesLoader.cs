using System.Text;

namespace AIIDE.Memory;

public static class ProjectRulesLoader
{
    private const int MaxRuleFileBytes = 16_384;
    private const int MaxCombinedRuleChars = 24_576;

    private static readonly string[] CandidateRuleFiles =
    [
        "AGENTS.md",
        ".rules",
        ".aiide/rules.md"
    ];

    public static async Task<IReadOnlyList<ProjectRuleDocument>> LoadAsync(
        string workspacePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return [];
        }

        var rootPath = Path.GetFullPath(workspacePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = rootPath + Path.DirectorySeparatorChar;
        var results = new List<ProjectRuleDocument>();
        var totalChars = 0;

        foreach (var relativePath in CandidateRuleFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(Path.Combine(rootPath, relativePath));
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (HasReparsePointInPath(rootPath, fullPath) || !File.Exists(fullPath))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(fullPath);
                if (info.Length == 0)
                {
                    continue;
                }

                var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
                var truncatedByBytes = bytes.Length > MaxRuleFileBytes;
                var slice = truncatedByBytes ? bytes.AsSpan(0, MaxRuleFileBytes) : bytes.AsSpan();
                var text = DecodeUtf8Lossy(slice).Trim();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (truncatedByBytes)
                {
                    text += "\n\n[Rule file truncated at 16 KB]";
                }

                var remaining = MaxCombinedRuleChars - totalChars;
                if (remaining <= 0)
                {
                    break;
                }
                if (text.Length > remaining)
                {
                    text = text[..remaining] + "\n\n[Combined project rules truncated at 24 KB]";
                }

                results.Add(new ProjectRuleDocument(relativePath, text));
                totalChars += text.Length;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip unreadable rule files without blocking the agent turn.
            }
        }

        return results;
    }

    private static bool HasReparsePointInPath(string rootPath, string fullPath)
    {
        var relative = Path.GetRelativePath(rootPath, fullPath);
        var current = rootPath;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }
        return false;
    }

    private static string DecodeUtf8Lossy(ReadOnlySpan<byte> bytes)
    {
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false)
            .GetString(bytes);
    }
}
