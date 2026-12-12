using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIIDE.Memory;

public sealed record SupabaseAuthSession(
    string AccessToken,
    string RefreshToken,
    string UserEmail,
    string UserId);

public sealed record SupabaseSignUpResult(
    SupabaseAuthSession? Session,
    bool NeedsEmailConfirmation,
    string Message);

public sealed record SupabaseSyncResult(
    int PushedSemantic,
    int PushedEpisodic,
    int PushedCheckpoints,
    int PulledSemantic,
    int PulledEpisodic,
    int PulledCheckpoints);

public sealed class SupabaseMemoryClient
{
    private readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public async Task<SupabaseAuthSession> SignInWithPasswordAsync(
        string supabaseUrl,
        string publishableKey,
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        var baseUri = ValidateSupabaseUrl(supabaseUrl);
        ValidateKey(publishableKey);

        var body = new JsonObject
        {
            ["email"] = email.Trim(),
            ["password"] = password
        };
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(baseUri, "/auth/v1/token?grant_type=password"))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("apikey", publishableKey.Trim());

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Supabase sign-in failed: {ReadSupabaseError(responseText)}");
        }

        return ParseSession(responseText, email.Trim());
    }

    public async Task<SupabaseSignUpResult> SignUpAsync(
        string supabaseUrl,
        string publishableKey,
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        var baseUri = ValidateSupabaseUrl(supabaseUrl);
        ValidateKey(publishableKey);

        var body = new JsonObject
        {
            ["email"] = email.Trim(),
            ["password"] = password
        };
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(baseUri, "/auth/v1/signup"))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("apikey", publishableKey.Trim());

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Supabase sign-up failed: {ReadSupabaseError(responseText)}");
        }

        using var doc = JsonDocument.Parse(responseText);
        if (doc.RootElement.TryGetProperty("access_token", out var tokenElement) &&
            tokenElement.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(tokenElement.GetString()))
        {
            var session = ParseSession(responseText, email.Trim());
            return new SupabaseSignUpResult(session, false, "Signed up and signed in.");
        }

        return new SupabaseSignUpResult(
            null,
            true,
            "Account created. Check your email to confirm your address, then click Sign In.");
    }

    public async Task<SupabaseAuthSession> RefreshSessionAsync(
        string supabaseUrl,
        string publishableKey,
        string refreshToken,
        string fallbackEmail,
        CancellationToken cancellationToken = default)
    {
        var baseUri = ValidateSupabaseUrl(supabaseUrl);
        ValidateKey(publishableKey);

        var body = new JsonObject
        {
            ["refresh_token"] = refreshToken
        };
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(baseUri, "/auth/v1/token?grant_type=refresh_token"))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("apikey", publishableKey.Trim());

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Supabase session refresh failed: {ReadSupabaseError(responseText)}");
        }

        return ParseSession(responseText, fallbackEmail);
    }

    public async Task<SupabaseSyncResult> SyncWorkspaceAsync(
        AiProviderSettings settings,
        AiMemoryStore memoryStore,
        string workspaceKey,
        Func<SupabaseAuthSession, Task>? onSessionRefreshed = null,
        CancellationToken cancellationToken = default)
    {
        if (!settings.HasSupabaseSession)
        {
            throw new InvalidOperationException("Sign in to Supabase in AI Builder Settings first.");
        }

        var activeSettings = settings;
        var userId = GetUserIdFromJwt(activeSettings.SupabaseAccessToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("Supabase session token does not contain a valid user subject.");
        }

        // 1. Push dirty semantic memories
        var dirtySemantic = await memoryStore.GetDirtySemanticMemoriesAsync(100);
        var pushedSemantic = 0;
        if (dirtySemantic.Count > 0)
        {
            var rows = new JsonArray();
            foreach (var item in dirtySemantic)
            {
                var row = new JsonObject
                {
                    ["client_id"] = item.ClientId,
                    ["user_id"] = userId,
                    ["workspace_key"] = item.WorkspaceKey,
                    ["workspace_name"] = item.WorkspaceName,
                    ["category"] = item.Category,
                    ["title"] = item.Title,
                    ["content"] = item.Content,
                    ["tags"] = ToJsonStringArray(item.Tags),
                    ["source_model"] = item.SourceModel,
                    ["embedding_model"] = item.EmbeddingModel,
                    ["embedding"] = item.Embedding is { Length: > 0 } ? FormatPgVector(item.Embedding) : null,
                    ["updated_at"] = item.UpdatedUtc.ToString("O")
                };
                rows.Add(row);
            }

            (activeSettings, _) = await SendAuthorizedAsync(
                activeSettings,
                HttpMethod.Post,
                "/rest/v1/aiide_semantic_memories?on_conflict=user_id,client_id",
                rows.ToJsonString(),
                "resolution=merge-duplicates,return=minimal",
                onSessionRefreshed,
                cancellationToken);
            await memoryStore.MarkSemanticMemoriesSyncedAsync(dirtySemantic.Select(x => x.ClientId));
            pushedSemantic = dirtySemantic.Count;
        }

        // 2. Push dirty episodic memories
        var dirtyEpisodic = await memoryStore.GetDirtyEpisodicMemoriesAsync(100);
        var pushedEpisodic = 0;
        if (dirtyEpisodic.Count > 0)
        {
            var rows = new JsonArray();
            foreach (var item in dirtyEpisodic)
            {
                rows.Add(new JsonObject
                {
                    ["client_id"] = item.ClientId,
                    ["user_id"] = userId,
                    ["workspace_key"] = item.WorkspaceKey,
                    ["workspace_name"] = item.WorkspaceName,
                    ["event_type"] = item.EventType,
                    ["summary"] = item.Summary,
                    ["what_failed"] = item.WhatFailed,
                    ["what_fixed_it"] = item.WhatFixedIt,
                    ["related_files"] = ToJsonStringArray(item.RelatedFiles),
                    ["source_model"] = item.SourceModel,
                    ["created_at"] = item.CreatedUtc.ToString("O")
                });
            }

            (activeSettings, _) = await SendAuthorizedAsync(
                activeSettings,
                HttpMethod.Post,
                "/rest/v1/aiide_episodic_memories?on_conflict=user_id,client_id",
                rows.ToJsonString(),
                "resolution=merge-duplicates,return=minimal",
                onSessionRefreshed,
                cancellationToken);
            await memoryStore.MarkEpisodicMemoriesSyncedAsync(dirtyEpisodic.Select(x => x.ClientId));
            pushedEpisodic = dirtyEpisodic.Count;
        }

        // 3. Push dirty checkpoints
        var dirtyCheckpoints = await memoryStore.GetDirtyCheckpointsAsync(100);
        var pushedCheckpoints = 0;
        if (dirtyCheckpoints.Count > 0)
        {
            var rows = new JsonArray();
            foreach (var item in dirtyCheckpoints)
            {
                rows.Add(new JsonObject
                {
                    ["client_id"] = item.ClientId,
                    ["user_id"] = userId,
                    ["workspace_key"] = item.WorkspaceKey,
                    ["workspace_name"] = item.WorkspaceName,
                    ["task_title"] = item.TaskTitle,
                    ["status"] = item.Status,
                    ["completed_steps"] = ToJsonStringArray(item.CompletedSteps),
                    ["remaining_steps"] = ToJsonStringArray(item.RemainingSteps),
                    ["active_files"] = ToJsonStringArray(item.ActiveFiles),
                    ["notes"] = item.Notes,
                    ["source_model"] = item.SourceModel,
                    ["updated_at"] = item.UpdatedUtc.ToString("O")
                });
            }

            (activeSettings, _) = await SendAuthorizedAsync(
                activeSettings,
                HttpMethod.Post,
                "/rest/v1/aiide_task_checkpoints?on_conflict=user_id,client_id",
                rows.ToJsonString(),
                "resolution=merge-duplicates,return=minimal",
                onSessionRefreshed,
                cancellationToken);
            await memoryStore.MarkCheckpointsSyncedAsync(dirtyCheckpoints.Select(x => x.ClientId));
            pushedCheckpoints = dirtyCheckpoints.Count;
        }

        // 4. Pull remote semantic memories (workspace + global)
        var escapedWs = EscapePostgrestValue(workspaceKey);
        var localSemantic = (await memoryStore.ListSemanticMemoriesAsync(workspaceKey, 500))
            .ToDictionary(e => e.ClientId, StringComparer.Ordinal);
        (activeSettings, var semResponse) = await SendAuthorizedAsync(
            activeSettings,
            HttpMethod.Get,
            $"/rest/v1/aiide_semantic_memories?select=client_id,workspace_key,workspace_name,category,title,content,tags,source_model,embedding_model,embedding,updated_at&or=(workspace_key.eq.{escapedWs},workspace_key.eq.global)&order=updated_at.desc&limit=100",
            null,
            null,
            onSessionRefreshed,
            cancellationToken);
        var pulledSemantic = 0;
        using (var doc = JsonDocument.Parse(semResponse))
        {
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var clientId = el.GetProperty("client_id").GetString()!;
                var updatedUtc = DateTimeOffset.Parse(el.GetProperty("updated_at").GetString()!);
                if (localSemantic.TryGetValue(clientId, out var existing) &&
                    (existing.DirtySync || existing.UpdatedUtc >= updatedUtc))
                {
                    continue;
                }

                var entry = new SemanticMemoryEntry(
                    clientId,
                    el.GetProperty("workspace_key").GetString()!,
                    el.GetProperty("workspace_name").GetString() ?? string.Empty,
                    el.GetProperty("category").GetString() ?? "fact",
                    el.GetProperty("title").GetString() ?? string.Empty,
                    el.GetProperty("content").GetString() ?? string.Empty,
                    ReadStringArray(el, "tags"),
                    GetOptionalString(el, "source_model"),
                    GetOptionalString(el, "embedding_model"),
                    ParsePgVector(el, "embedding"),
                    updatedUtc,
                    DirtySync: false);
                await memoryStore.UpsertSemanticMemoryAsync(entry);
                pulledSemantic++;
            }
        }

        // 5. Pull remote episodic memories
        var localEpisodic = (await memoryStore.ListEpisodicMemoriesAsync(workspaceKey, 500))
            .ToDictionary(e => e.ClientId, StringComparer.Ordinal);
        (activeSettings, var epResponse) = await SendAuthorizedAsync(
            activeSettings,
            HttpMethod.Get,
            $"/rest/v1/aiide_episodic_memories?select=client_id,workspace_key,workspace_name,event_type,summary,what_failed,what_fixed_it,related_files,source_model,created_at&workspace_key=eq.{escapedWs}&order=created_at.desc&limit=100",
            null,
            null,
            onSessionRefreshed,
            cancellationToken);
        var pulledEpisodic = 0;
        using (var doc = JsonDocument.Parse(epResponse))
        {
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var clientId = el.GetProperty("client_id").GetString()!;
                if (localEpisodic.ContainsKey(clientId))
                {
                    continue;
                }

                var entry = new EpisodicMemoryEntry(
                    clientId,
                    el.GetProperty("workspace_key").GetString()!,
                    el.GetProperty("workspace_name").GetString() ?? string.Empty,
                    el.GetProperty("event_type").GetString() ?? "task_outcome",
                    el.GetProperty("summary").GetString() ?? string.Empty,
                    GetOptionalString(el, "what_failed"),
                    GetOptionalString(el, "what_fixed_it"),
                    ReadStringArray(el, "related_files"),
                    GetOptionalString(el, "source_model"),
                    DateTimeOffset.Parse(el.GetProperty("created_at").GetString()!),
                    DirtySync: false);
                await memoryStore.UpsertEpisodicMemoryAsync(entry);
                pulledEpisodic++;
            }
        }

        // 6. Pull remote checkpoints
        var localCheckpoints = (await memoryStore.ListCheckpointsAsync(workspaceKey, 100))
            .ToDictionary(e => e.ClientId, StringComparer.Ordinal);
        (_, var cpResponse) = await SendAuthorizedAsync(
            activeSettings,
            HttpMethod.Get,
            $"/rest/v1/aiide_task_checkpoints?select=client_id,workspace_key,workspace_name,task_title,status,completed_steps,remaining_steps,active_files,notes,source_model,updated_at&workspace_key=eq.{escapedWs}&order=updated_at.desc&limit=50",
            null,
            null,
            onSessionRefreshed,
            cancellationToken);
        var pulledCheckpoints = 0;
        using (var doc = JsonDocument.Parse(cpResponse))
        {
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var clientId = el.GetProperty("client_id").GetString()!;
                var updatedUtc = DateTimeOffset.Parse(el.GetProperty("updated_at").GetString()!);
                if (localCheckpoints.TryGetValue(clientId, out var existing) &&
                    (existing.DirtySync || existing.UpdatedUtc >= updatedUtc))
                {
                    continue;
                }

                var entry = new TaskCheckpointEntry(
                    clientId,
                    el.GetProperty("workspace_key").GetString()!,
                    el.GetProperty("workspace_name").GetString() ?? string.Empty,
                    el.GetProperty("task_title").GetString() ?? string.Empty,
                    el.GetProperty("status").GetString() ?? "in_progress",
                    ReadStringArray(el, "completed_steps"),
                    ReadStringArray(el, "remaining_steps"),
                    ReadStringArray(el, "active_files"),
                    GetOptionalString(el, "notes") ?? string.Empty,
                    GetOptionalString(el, "source_model"),
                    updatedUtc,
                    DirtySync: false);
                await memoryStore.UpsertTaskCheckpointAsync(entry);
                pulledCheckpoints++;
            }
        }

        return new SupabaseSyncResult(
            pushedSemantic,
            pushedEpisodic,
            pushedCheckpoints,
            pulledSemantic,
            pulledEpisodic,
            pulledCheckpoints);
    }

    public async Task<IReadOnlyList<SemanticMemoryEntry>> HybridSearchSemanticAsync(
        AiProviderSettings settings,
        string workspaceKey,
        string queryText,
        float[]? queryEmbedding,
        string? embeddingModel,
        int matchCount = 8,
        Func<SupabaseAuthSession, Task>? onSessionRefreshed = null,
        CancellationToken cancellationToken = default)
    {
        if (!settings.HasSupabaseSession)
        {
            return [];
        }

        var payload = new JsonObject
        {
            ["p_workspace_key"] = workspaceKey,
            ["p_query_text"] = queryText,
            ["p_query_embedding"] = queryEmbedding is { Length: > 0 } ? FormatPgVector(queryEmbedding) : null,
            ["p_embedding_model"] = string.IsNullOrWhiteSpace(embeddingModel) ? null : embeddingModel,
            ["p_match_count"] = Math.Clamp(matchCount, 1, 30),
            ["p_full_text_weight"] = 1.0,
            ["p_semantic_weight"] = 1.0,
            ["p_rrf_k"] = 50
        };

        (_, var responseText) = await SendAuthorizedAsync(
            settings,
            HttpMethod.Post,
            "/rest/v1/rpc/aiide_hybrid_search_memories",
            payload.ToJsonString(),
            null,
            onSessionRefreshed,
            cancellationToken);

        var results = new List<SemanticMemoryEntry>();
        using var doc = JsonDocument.Parse(responseText);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            results.Add(new SemanticMemoryEntry(
                el.GetProperty("client_id").GetString()!,
                el.GetProperty("workspace_key").GetString()!,
                el.GetProperty("workspace_name").GetString() ?? string.Empty,
                el.GetProperty("category").GetString() ?? "fact",
                el.GetProperty("title").GetString() ?? string.Empty,
                el.GetProperty("content").GetString() ?? string.Empty,
                ReadStringArray(el, "tags"),
                GetOptionalString(el, "source_model"),
                embeddingModel,
                null,
                DateTimeOffset.Parse(el.GetProperty("updated_at").GetString()!),
                DirtySync: false,
                Score: el.TryGetProperty("rrf_score", out var scoreEl) && scoreEl.ValueKind == JsonValueKind.Number
                    ? scoreEl.GetDouble()
                    : 0.0));
        }

        return results;
    }

    public async Task DeleteSemanticMemoryAsync(
        AiProviderSettings settings,
        string clientId,
        Func<SupabaseAuthSession, Task>? onSessionRefreshed = null,
        CancellationToken cancellationToken = default)
    {
        if (!settings.HasSupabaseSession)
        {
            return;
        }

        await SendAuthorizedAsync(
            settings,
            HttpMethod.Delete,
            $"/rest/v1/aiide_semantic_memories?client_id=eq.{EscapePostgrestValue(clientId)}",
            null,
            null,
            onSessionRefreshed,
            cancellationToken);
    }

    private async Task<(AiProviderSettings Settings, string Body)> SendAuthorizedAsync(
        AiProviderSettings settings,
        HttpMethod method,
        string relativeUrl,
        string? jsonBody,
        string? preferHeader,
        Func<SupabaseAuthSession, Task>? onSessionRefreshed,
        CancellationToken cancellationToken)
    {
        var baseUri = ValidateSupabaseUrl(settings.SupabaseUrl);
        ValidateKey(settings.SupabasePublishableKey);
        var activeSettings = settings;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(baseUri, relativeUrl));
            request.Headers.Add("apikey", activeSettings.SupabasePublishableKey.Trim());
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", activeSettings.SupabaseAccessToken);
            if (!string.IsNullOrWhiteSpace(preferHeader))
            {
                request.Headers.Add("Prefer", preferHeader);
            }
            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized &&
                attempt == 0 &&
                !string.IsNullOrWhiteSpace(activeSettings.SupabaseRefreshToken))
            {
                var refreshed = await RefreshSessionAsync(
                    activeSettings.SupabaseUrl,
                    activeSettings.SupabasePublishableKey,
                    activeSettings.SupabaseRefreshToken,
                    activeSettings.SupabaseUserEmail,
                    cancellationToken);
                activeSettings = activeSettings with
                {
                    SupabaseAccessToken = refreshed.AccessToken,
                    SupabaseRefreshToken = refreshed.RefreshToken,
                    SupabaseUserEmail = refreshed.UserEmail
                };
                if (onSessionRefreshed is not null)
                {
                    await onSessionRefreshed(refreshed);
                }
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Supabase API returned {(int)response.StatusCode}: {ReadSupabaseError(responseBody)}");
            }

            return (activeSettings, responseBody);
        }

        throw new InvalidOperationException("Supabase request failed after refreshing session.");
    }

    private static SupabaseAuthSession ParseSession(string json, string fallbackEmail)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var accessToken = root.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Missing Supabase access_token.");
        var refreshToken = root.TryGetProperty("refresh_token", out var refreshEl) &&
                           refreshEl.ValueKind == JsonValueKind.String
            ? refreshEl.GetString() ?? string.Empty
            : string.Empty;

        var email = fallbackEmail;
        var userId = GetUserIdFromJwt(accessToken) ?? string.Empty;
        if (root.TryGetProperty("user", out var userEl) && userEl.ValueKind == JsonValueKind.Object)
        {
            if (userEl.TryGetProperty("email", out var emailEl) && emailEl.ValueKind == JsonValueKind.String)
            {
                email = emailEl.GetString() ?? email;
            }
            if (userEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                userId = idEl.GetString() ?? userId;
            }
        }

        return new SupabaseAuthSession(accessToken, refreshToken, email, userId);
    }

    public static string? GetUserIdFromJwt(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2)
            {
                return null;
            }
            var payload = parts[1]
                .Replace('-', '+')
                .Replace('_', '/');
            switch (payload.Length % 4)
            {
                case 2: payload += "=="; break;
                case 3: payload += "="; break;
            }
            var bytes = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.TryGetProperty("sub", out var subEl) && subEl.ValueKind == JsonValueKind.String
                ? subEl.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static Uri ValidateSupabaseUrl(string supabaseUrl)
    {
        if (!Uri.TryCreate(supabaseUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("Set a valid Supabase URL in AI Builder Settings.");
        }
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Supabase URL must use HTTPS.");
        }
        return uri;
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException("Set the Supabase publishable key in AI Builder Settings.");
        }
    }

    private static string EscapePostgrestValue(string value)
    {
        return Uri.EscapeDataString(value);
    }

    private static JsonArray ToJsonStringArray(IReadOnlyList<string> items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            arr.Add(item);
        }
        return arr;
    }

    private static string FormatPgVector(float[] vector)
    {
        var builder = new StringBuilder(vector.Length * 10);
        builder.Append('[');
        for (var i = 0; i < vector.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }
            builder.Append(vector[i].ToString("G9", CultureInfo.InvariantCulture));
        }
        builder.Append(']');
        return builder.ToString();
    }

    private static float[]? ParsePgVector(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.Array)
        {
            var list = new List<float>();
            foreach (var item in el.EnumerateArray())
            {
                list.Add(item.GetSingle());
            }
            return list.Count > 0 ? list.ToArray() : null;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(raw) || raw.Length < 2)
            {
                return null;
            }
            raw = raw.Trim('[', ']');
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }
            var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var vec = new float[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out vec[i]))
                {
                    return null;
                }
            }
            return vec;
        }

        return null;
    }

    private static string[] ReadStringArray(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var items = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    items.Add(value);
                }
            }
        }
        return items.ToArray();
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName)
    {
        return obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }

    private static string ReadSupabaseError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            foreach (var prop in new[] { "msg", "message", "error_description", "error" })
            {
                if (root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                {
                    return el.GetString() ?? body;
                }
            }
        }
        catch
        {
            // Return raw body when not JSON.
        }
        return string.IsNullOrWhiteSpace(body) ? "Request failed." : body;
    }
}
