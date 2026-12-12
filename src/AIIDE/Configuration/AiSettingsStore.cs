using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIIDE.Configuration;

public sealed class AiSettingsStore
{
    private readonly string _settingsPath;
    private readonly string _credentialPath;
    private readonly string _supabaseSessionPath;

    public AiSettingsStore()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AIIDE");
        _settingsPath = Path.Combine(directory, "ai-settings.json");
        _credentialPath = Path.Combine(directory, "nvidia-api-key.bin");
        _supabaseSessionPath = Path.Combine(directory, "supabase-session.bin");
    }

    public async Task<AiProviderSettings> LoadAsync()
    {
        var settings = AiProviderSettings.Default;
        if (File.Exists(_settingsPath))
        {
            var json = await File.ReadAllTextAsync(_settingsPath);
            var saved = JsonSerializer.Deserialize<PersistedSettings>(json);
            if (saved is not null)
            {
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
                    SupabaseUserEmail = saved.SupabaseUserEmail ?? string.Empty
                };
            }
        }

        var apiKey = File.Exists(_credentialPath)
            ? await ReadProtectedStringAsync(_credentialPath)
            : string.Empty;

        var session = File.Exists(_supabaseSessionPath)
            ? await ReadSupabaseSessionAsync()
            : null;

        return settings with
        {
            ApiKey = apiKey,
            SupabaseUserEmail = string.IsNullOrWhiteSpace(session?.UserEmail)
                ? settings.SupabaseUserEmail
                : session.UserEmail,
            SupabaseAccessToken = session?.AccessToken ?? string.Empty,
            SupabaseRefreshToken = session?.RefreshToken ?? string.Empty
        };
    }

    public async Task SaveAsync(AiProviderSettings settings, bool clearApiKey)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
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
            settings.SupabaseUserEmail.Trim());
        var json = JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true });
        await WriteAtomicallyAsync(_settingsPath, Encoding.UTF8.GetBytes(json));

        if (clearApiKey)
        {
            if (File.Exists(_credentialPath))
            {
                File.Delete(_credentialPath);
            }
        }
        else if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            await WriteProtectedStringAsync(_credentialPath, settings.ApiKey.Trim());
        }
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
        string? SupabaseUserEmail = null);

    private sealed record PersistedSupabaseSession(
        string AccessToken,
        string RefreshToken,
        string UserEmail);
}
