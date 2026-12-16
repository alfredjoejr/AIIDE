using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AIIDE.Workspace;

public static partial class WorkspaceIdentity
{
    public static (string WorkspaceKey, string WorkspaceName) Compute(string workspacePath)
    {
        var fullPath = Path.GetFullPath(workspacePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var workspaceName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(workspaceName))
        {
            workspaceName = fullPath;
        }

        var originUrl = TryReadGitOriginUrl(fullPath);
        var identitySource = originUrl is not null
            ? $"git:{NormalizeGitRemote(originUrl)}"
            : $"path:{fullPath.ToLowerInvariant()}";

        var slugSource = originUrl is not null
            ? ExtractRepoSlug(originUrl) ?? workspaceName
            : workspaceName;
        var slug = SanitizeSlug(slugSource);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identitySource))).ToLowerInvariant();
        return ($"{slug}:{hash[..16]}", workspaceName);
    }

    public static string NewClientId()
    {
        return $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
    }

    private static string? TryReadGitOriginUrl(string workspaceRoot)
    {
        try
        {
            var gitDir = Path.Combine(workspaceRoot, ".git");
            if (!Directory.Exists(gitDir) ||
                (File.GetAttributes(gitDir) & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            var configPath = Path.Combine(gitDir, "config");
            if (!File.Exists(configPath) ||
                (File.GetAttributes(configPath) & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            var inOriginSection = false;
            foreach (var rawLine in File.ReadLines(configPath))
            {
                var line = rawLine.Trim();
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inOriginSection = line.Equals("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (inOriginSection && line.StartsWith("url", StringComparison.OrdinalIgnoreCase))
                {
                    var equalsIndex = line.IndexOf('=');
                    if (equalsIndex > 0)
                    {
                        var url = line[(equalsIndex + 1)..].Trim();
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            return url;
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall back to normalized path identity when .git/config cannot be read.
        }

        return null;
    }

    private static string NormalizeGitRemote(string rawUrl)
    {
        var trimmed = rawUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.Host.ToLowerInvariant();
            var path = uri.AbsolutePath.Trim('/').TrimEndSuffix(".git").ToLowerInvariant();
            return string.IsNullOrEmpty(path) ? host : $"{host}/{path}";
        }

        // Handle SCP-style SSH remotes like git@github.com:org/repo.git
        var atIndex = trimmed.IndexOf('@');
        if (atIndex >= 0)
        {
            trimmed = trimmed[(atIndex + 1)..];
        }
        trimmed = trimmed.Replace(':', '/');
        return trimmed.Trim('/').TrimEndSuffix(".git").ToLowerInvariant();
    }

    private static string? ExtractRepoSlug(string rawUrl)
    {
        var normalized = NormalizeGitRemote(rawUrl);
        var lastSlash = normalized.LastIndexOf('/');
        if (lastSlash >= 0 && lastSlash + 1 < normalized.Length)
        {
            return normalized[(lastSlash + 1)..];
        }
        return null;
    }

    private static string SanitizeSlug(string value)
    {
        var lower = SlugRegex().Replace(value.ToLowerInvariant(), "-").Trim('-');
        if (string.IsNullOrWhiteSpace(lower))
        {
            return "ws";
        }
        return lower.Length > 24 ? lower[..24].TrimEnd('-') : lower;
    }

    private static string TrimEndSuffix(this string value, string suffix)
    {
        return value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? value[..^suffix.Length]
            : value;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugRegex();
}
