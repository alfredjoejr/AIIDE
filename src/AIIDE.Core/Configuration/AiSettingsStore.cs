using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIIDE.Configuration;

public sealed class AiSettingsStore
{
    private const int MaxRecentWorkspaces = 8;
    private readonly string _settingsPath;
    private readonly string _credentialPath;
    private readonly string _ollamaCredentialPath;
    private readonly string _supabaseSessionPath;

    public AiSettingsStore(string? baseDirectory = null)
    {
        var directory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIIDE")
            : baseDirectory;
        _settingsPath = Path.Combine(directory, "ai-settings.json");
        _credentialPath = Path.Combine(directory, "nvidia-api-key.bin");
        _ollamaCredentialPath = Path.Combine(directory, "ollama-api-key.bin");
        _supabaseSessionPath = Path.Combine(directory, "supabase-session.bin");
    }

    public async Task<AiProviderSettings> LoadAsync()
    {
        var settings = AiProviderSettings.Default;
        if (File.Exists(_settingsPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(_settingsPath);
                var saved = JsonSerializer.Deserialize<PersistedSettings>(json);
                if (saved is not null)
                {
                    var editMode = string.Equals(saved.EditMode, "auto", StringComparison.OrdinalIgnoreCase)
                        ? AiEditMode.Auto
                        : AiEditMode.Review;
                    var providerKind = string.Equals(saved.ProviderKind, "ollama", StringComparison.OrdinalIgnoreCase)
                        ? AiProviderKind.Ollama
                        : AiProviderKind.Nvidia;
                    settings = settings with
                    {
                        BaseUrl = string.IsNullOrWhiteSpace(saved.BaseUrl)
                            ? settings.BaseUrl
                            : saved.BaseUrl,
                        Model = string.IsNullOrWhiteSpace(saved.Model)
                            ? settings.Model
                            : saved.Model,
                        EmbeddingModel = saved.EmbeddingModel ?? string.Empty,
                        SupabaseUrl = string.IsNullOrWhiteSpace(saved.SupabaseUrl)
                            ? AiProviderSettings.DefaultSupabaseUrl
                            : saved.SupabaseUrl,
                        SupabasePublishableKey = string.IsNullOrWhiteSpace(saved.SupabasePublishableKey)
                            ? AiProviderSettings.DefaultSupabasePublishableKey
                            : saved.SupabasePublishableKey,
                        SupabaseUserEmail = saved.SupabaseUserEmail ?? string.Empty,
                        EditMode = editMode,
                        LastWorkspacePath = saved.LastWorkspacePath?.Trim() ?? string.Empty,
                        RecentWorkspaces = NormalizeWorkspaceList(saved.RecentWorkspaces),
                        AgentPanelVisible = saved.AgentPanelVisible ?? false,
                        ProviderKind = providerKind,
                        OllamaBaseUrl = string.IsNullOrWhiteSpace(saved.OllamaBaseUrl)
                            ? AiProviderSettings.DefaultOllamaBaseUrl
                            : saved.OllamaBaseUrl.Trim(),
                        OllamaModel = string.IsNullOrWhiteSpace(saved.OllamaModel)
                            ? AiProviderSettings.DefaultOllamaModel
                            : saved.OllamaModel.Trim()
                    };
                }
            }
            catch
            {
                // Keep defaults if settings JSON is unreadable, without discarding DPAPI credentials.
            }
        }

        var apiKey = await ReloadSavedApiKeyAsync();
        var ollamaApiKey = await ReloadSavedOllamaApiKeyAsync();

        var session = File.Exists(_supabaseSessionPath)
            ? await ReadSupabaseSessionAsync()
            : null;

        return settings with
        {
            ApiKey = apiKey,
            OllamaApiKey = ollamaApiKey,
            SupabaseUserEmail = string.IsNullOrWhiteSpace(session?.UserEmail)
                ? settings.SupabaseUserEmail
                : session.UserEmail,
            SupabaseAccessToken = session?.AccessToken ?? string.Empty,
            SupabaseRefreshToken = session?.RefreshToken ?? string.Empty
        };
    }

    public async Task<string> ReloadSavedApiKeyAsync()
    {
        return await ReloadProtectedKeyAsync(_credentialPath);
    }

    public async Task<string> ReloadSavedOllamaApiKeyAsync()
    {
        return await ReloadProtectedKeyAsync(_ollamaCredentialPath);
    }

    private static async Task<string> ReloadProtectedKeyAsync(string path)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }
        try
        {
            return await ReadProtectedStringAsync(path);
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task SavePreferencesOnlyAsync(AiProviderSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var json = BuildPersistedJson(settings);
        await WriteAtomicallyAsync(_settingsPath, Encoding.UTF8.GetBytes(json));
    }

    public async Task SaveAsync(
        AiProviderSettings settings,
        bool clearApiKey,
        bool clearOllamaApiKey = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var json = BuildPersistedJson(settings);
        await WriteAtomicallyAsync(_settingsPath, Encoding.UTF8.GetBytes(json));

        await SaveOrClearKeyAsync(_credentialPath, settings.ApiKey, clearApiKey);
        await SaveOrClearKeyAsync(_ollamaCredentialPath, settings.OllamaApiKey, clearOllamaApiKey);
    }

    private static async Task SaveOrClearKeyAsync(string path, string key, bool clear)
    {
        if (clear)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        else if (!string.IsNullOrWhiteSpace(key))
        {
            await WriteProtectedStringAsync(path, key.Trim());
        }
    }

    private static string BuildPersistedJson(AiProviderSettings settings)
    {
        var persisted = new PersistedSettings(
            settings.BaseUrl.Trim(),
            settings.Model.Trim(),
            settings.EmbeddingModel.Trim(),
            string.IsNullOrWhiteSpace(settings.SupabaseUrl)
                ? AiProviderSettings.DefaultSupabaseUrl
                : settings.SupabaseUrl.Trim(),
            string.IsNullOrWhiteSpace(settings.SupabasePublishableKey)
                ? AiProviderSettings.DefaultSupabasePublishableKey
                : settings.SupabasePublishableKey.Trim(),
            settings.SupabaseUserEmail.Trim(),
            settings.EditMode == AiEditMode.Auto ? "auto" : "review",
            settings.LastWorkspacePath.Trim(),
            NormalizeWorkspaceList(settings.RecentWorkspaces),
            settings.AgentPanelVisible,
            settings.ProviderKind == AiProviderKind.Ollama ? "ollama" : "nvidia",
            settings.OllamaBaseUrl.Trim(),
            settings.OllamaModel.Trim());
        return JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string[] NormalizeWorkspaceList(IEnumerable<string>? paths)
    {
        if (paths is null)
        {
            return [];
        }

        var result = new List<string>(MaxRecentWorkspaces);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
                if (result.Count >= MaxRecentWorkspaces)
                {
                    break;
                }
            }
        }
        return [.. result];
    }

    public async Task SaveSupabaseSessionAsync(string accessToken, string refreshToken, string userEmail)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_supabaseSessionPath)!);
        var payload = new PersistedSupabaseSession(accessToken, refreshToken, userEmail);
        var json = JsonSerializer.Serialize(payload);
        await WriteProtectedStringAsync(_supabaseSessionPath, json);
    }

    public Task ClearSupabaseSessionAsync()
    {
        if (File.Exists(_supabaseSessionPath))
        {
            File.Delete(_supabaseSessionPath);
        }
        return Task.CompletedTask;
    }

    private async Task<PersistedSupabaseSession?> ReadSupabaseSessionAsync()
    {
        try
        {
            var json = await ReadProtectedStringAsync(_supabaseSessionPath);
            return JsonSerializer.Deserialize<PersistedSupabaseSession>(json);
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteProtectedStringAsync(string path, string value)
    {
        var plaintext = Encoding.UTF8.GetBytes(value);
        try
        {
            var protectedBytes = ProtectedData.Protect(
                plaintext,
                optionalEntropy: null,
                DataProtectionScope.CurrentUser);
            await WriteAtomicallyAsync(path, protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static async Task<string> ReadProtectedStringAsync(string path)
    {
        var protectedBytes = await File.ReadAllBytesAsync(path);
        var plaintext = ProtectedData.Unprotect(
            protectedBytes,
            optionalEntropy: null,
            DataProtectionScope.CurrentUser);
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static async Task WriteAtomicallyAsync(string path, byte[] bytes)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private sealed record PersistedSettings(
        string BaseUrl,
        string Model,
        string? EmbeddingModel = null,
        string? SupabaseUrl = null,
        string? SupabasePublishableKey = null,
        string? SupabaseUserEmail = null,
        string? EditMode = null,
        string? LastWorkspacePath = null,
        string[]? RecentWorkspaces = null,
        bool? AgentPanelVisible = null,
        string? ProviderKind = null,
        string? OllamaBaseUrl = null,
        string? OllamaModel = null);

    private sealed record PersistedSupabaseSession(
        string AccessToken,
        string RefreshToken,
        string UserEmail);
}
