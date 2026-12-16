using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIIDE.Agent;

public sealed class NvidiaChatClient
{
    public const int TargetEmbeddingDimensions = 1024;
    private const int DefaultMaxTokens = 16384;
    private const int VisionMaxTokens = 4096;
    private const string DefaultNvidiaVisionModel = "nvidia/nemotron-3.5-super-vl-120b-a12b";
    private static readonly TimeSpan InitialResponseTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StreamChunkTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OllamaInitialResponseTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan OllamaStreamChunkTimeout = TimeSpan.FromSeconds(180);

    private readonly HttpClient _httpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private const string ToolDefinitions = """
        [
          {
            "type": "function",
            "function": {
              "name": "list_workspace_files",
              "description": "List files and folders in workspace or a relative directory.",
              "parameters": {
                "type": "object",
                "properties": {
                  "directory": { "type": "string", "description": "Optional relative directory." }
                },
                "additionalProperties": false
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "read_workspace_file",
              "description": "Read a UTF-8 workspace file (optional 1-based line range, max 400 lines).",
              "parameters": {
                "type": "object",
                "properties": {
                  "path": { "type": "string", "description": "Workspace-relative file path." },
                  "start_line": { "type": "integer", "description": "Optional 1-based start line." },
                  "end_line": { "type": "integer", "description": "Optional 1-based end line." }
                },
                "required": ["path"],
                "additionalProperties": false
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "search_workspace",
              "description": "Lexical and symbol search across workspace files.",
              "parameters": {
                "type": "object",
                "properties": {
                  "query": { "type": "string", "description": "Search keywords or symbol." },
                  "directory": { "type": "string", "description": "Optional relative directory." }
                },
                "required": ["query"],
                "additionalProperties": false
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "propose_file_edit",
              "description": "Create or replace a workspace file. Use delete_workspace_file to delete.",
              "parameters": {
                "type": "object",
                "properties": {
                  "path": { "type": "string", "description": "Workspace-relative file path." },
                  "content": { "type": "string", "description": "Complete file text." },
                  "summary": { "type": "string", "description": "Short summary of change." }
                },
                "required": ["path", "content", "summary"],
                "additionalProperties": false
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "delete_workspace_file",
              "description": "Delete a workspace file or directory.",
              "parameters": {
                "type": "object",
                "properties": {
                  "path": { "type": "string", "description": "Relative file or directory path." },
                  "summary": { "type": "string", "description": "Reason for deletion." },
                  "recursive": { "type": "boolean", "description": "Set true for non-empty directories." }
                },
                "required": ["path", "summary"],
                "additionalProperties": false
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "save_semantic_memory",
              "description": "Save a durable fact, preference, architecture note, or convention to memory.",
              "parameters": {
                "type": "object",
                "properties": {
                  "category": { "type": "string", "enum": ["fact", "preference", "architecture", "convention"], "description": "Category." },
                  "title": { "type": "string", "description": "Short title." },
                  "content": { "type": "string", "description": "Durable detail." },
                  "scope": { "type": "string", "enum": ["workspace", "global"], "description": "Scope (default workspace)." },
                  "tags": { "type": "array", "items": { "type": "string" }, "description": "Optional tags." }
                },
                "required": ["category", "title", "content"],
                "additionalProperties": false
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "search_memory",
              "description": "Search cross-session semantic and episodic memory.",
              "parameters": {
                "type": "object",
                "properties": {
                  "query": { "type": "string", "description": "Search query." },
                  "layer": { "type": "string", "enum": ["all", "semantic", "episodic"], "description": "Layer filter." }
                },
                "required": ["query"],
                "additionalProperties": false
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "record_episodic_memory",
              "description": "Log a task outcome or error-fix trace to episodic memory.",
              "parameters": {
                "type": "object",
                "properties": {
                  "event_type": { "type": "string", "enum": ["task_outcome", "error_fix"], "description": "Trace type." },
                  "summary": { "type": "string", "description": "Outcome summary." },
                  "what_failed": { "type": "string", "description": "Optional failure detail." },
                  "what_fixed_it": { "type": "string", "description": "Optional fix detail." },
                  "related_files": { "type": "array", "items": { "type": "string" }, "description": "Optional related paths." }
                },
                "required": ["event_type", "summary"],
                "additionalProperties": false
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "save_task_checkpoint",
              "description": "Save a multi-step task checkpoint for resuming later.",
              "parameters": {
                "type": "object",
                "properties": {
                  "task_title": { "type": "string", "description": "Task title." },
                  "status": { "type": "string", "enum": ["in_progress", "paused", "completed", "abandoned"], "description": "Status." },
                  "completed_steps": { "type": "array", "items": { "type": "string" }, "description": "Completed steps." },
                  "remaining_steps": { "type": "array", "items": { "type": "string" }, "description": "Remaining steps." },
                  "active_files": { "type": "array", "items": { "type": "string" }, "description": "Optional active files." },
                  "notes": { "type": "string", "description": "Optional notes." }
                },
                "required": ["task_title", "status", "completed_steps", "remaining_steps"],
                "additionalProperties": false
              }
            }
          }
        ]
        """;

    public async Task<(string Reply, long ElapsedMs)> TestConnectionAsync(
        AiProviderSettings settings,
        CancellationToken cancellationToken)
    {
        var activeUrl = settings.EffectiveBaseUrl.Trim();
        var activeKey = settings.EffectiveApiKey;
        if (Uri.TryCreate(activeUrl, UriKind.Absolute, out var apiUri) &&
            apiUri.Host.Equals("integrate.api.nvidia.com", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(activeKey))
        {
            throw new InvalidOperationException("Enter your NVIDIA API key (nvapi-...) before testing.");
        }

        var sw = Stopwatch.StartNew();
        var completion = await CompleteAsync(
            settings,
            [new AiMessage("user", "Reply with the exact phrase: Endpoint online.")],
            includeTools: false,
            cancellationToken,
            maxTokens: 1024,
            enableThinking: false);
        sw.Stop();

        var reply = string.IsNullOrWhiteSpace(completion.Content)
            ? "(Connected, empty response)"
            : completion.Content.Trim();
        return (reply, sw.ElapsedMilliseconds);
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(
        AiProviderSettings settings,
        CancellationToken cancellationToken)
    {
        var endpoints = new List<Uri> { BuildEndpoint(settings.EffectiveBaseUrl, "/models") };
        if (settings.ProviderKind == AiProviderKind.Ollama)
        {
            endpoints.Add(BuildOllamaNativeEndpoint(settings.EffectiveBaseUrl, "/api/tags"));
        }

        for (var i = 0; i < endpoints.Count; i++)
        {
            var endpoint = endpoints[i];
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            ApplyRequestHeaders(request, endpoint, settings.EffectiveApiKey);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            if (response.StatusCode == HttpStatusCode.NotFound && i + 1 < endpoints.Count)
            {
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Model catalog returned {(int)response.StatusCode} ({response.ReasonPhrase}): {ReadErrorMessage(body)}",
                    null,
                    response.StatusCode);
            }

            using var doc = JsonDocument.Parse(body);
            var models = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        var id = idEl.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            models.Add(id);
                        }
                    }
                }
            }
            else if (doc.RootElement.TryGetProperty("models", out var ollamaModels) && ollamaModels.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ollamaModels.EnumerateArray())
                {
                    if (item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                    {
                        var name = nameEl.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            models.Add(name);
                        }
                    }
                }
            }

            return [.. models];
        }

        return [];
    }

    public async Task<AiCompletion> CompleteAsync(
        AiProviderSettings settings,
        IReadOnlyList<AiMessage> messages,
        bool includeTools,
        CancellationToken cancellationToken,
        int maxTokens = DefaultMaxTokens,
        bool? enableThinking = null,
        Action<string>? onStreamProgress = null,
        Action<string>? onPartialContent = null,
        Action<int>? onApproximateOutputTokens = null,
        bool forceTextOnly = false)
    {
        if (string.IsNullOrWhiteSpace(settings.EffectiveModel))
        {
            throw new InvalidOperationException("Set a model name in AI Builder settings.");
        }

        if (settings.ProviderKind == AiProviderKind.Ollama)
        {
            var nativeCompletion = await TryCompleteViaOllamaNativeAsync(
                settings,
                messages,
                includeTools && !forceTextOnly,
                cancellationToken,
                maxTokens,
                enableThinking,
                onStreamProgress,
                onPartialContent,
                onApproximateOutputTokens);
            if (nativeCompletion is not null)
            {
                return nativeCompletion;
            }
        }

        var endpoint = BuildEndpoint(settings.EffectiveBaseUrl, "/chat/completions");

        var hasImages = messages.Any(m => m.Images is { Count: > 0 });
        var activeModel = settings.EffectiveModel.Trim();
        var activeApiKey = settings.EffectiveApiKey;
        var effectiveMaxTokens = hasImages ? Math.Min(maxTokens, VisionMaxTokens) : maxTokens;
        var useTools = includeTools;
        var useStreamUsage = true;
        var useThinkingKwargs = !hasImages &&
                                endpoint.Host.EndsWith("nvidia.com", StringComparison.OrdinalIgnoreCase) &&
                                activeModel.StartsWith("nvidia/nemotron-3-", StringComparison.OrdinalIgnoreCase);
        var transientRetries = 0;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var requestBody = new JsonObject
            {
                ["model"] = activeModel,
                ["messages"] = BuildMessages(messages),
                ["temperature"] = 0.2,
                ["max_tokens"] = effectiveMaxTokens,
                ["stream"] = true
            };
            if (useStreamUsage)
            {
                requestBody["stream_options"] = new JsonObject
                {
                    ["include_usage"] = true
                };
            }
            if (useThinkingKwargs)
            {
                requestBody["chat_template_kwargs"] = new JsonObject
                {
                    ["enable_thinking"] = enableThinking ?? true
                };
            }
            if (useTools)
            {
                requestBody["tools"] = JsonNode.Parse(ToolDefinitions);
                requestBody["tool_choice"] = forceTextOnly ? "none" : "auto";
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            ApplyRequestHeaders(request, endpoint, activeApiKey);

            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerCts.CancelAfter(InitialResponseTimeout);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    headerCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Timed out after {(int)InitialResponseTimeout.TotalSeconds}s waiting for {activeModel} to respond.");
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    var mediaType = response.Content.Headers.ContentType?.MediaType;
                    if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                    {
                        var jsonBody = await response.Content.ReadAsStringAsync(cancellationToken);
                        return ParseJsonCompletion(jsonBody);
                    }

                    await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    return await ParseSseStreamAsync(
                        responseStream,
                        onStreamProgress,
                        StreamChunkTimeout,
                        cancellationToken,
                        onPartialContent,
                        onApproximateOutputTokens);
                }

                var statusCode = (int)response.StatusCode;
                string responseBody;
                try
                {
                    responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    responseBody = string.Empty;
                }

                var isTransient = statusCode is (int)HttpStatusCode.TooManyRequests or (int)HttpStatusCode.ServiceUnavailable or 502 or 504;
                if (isTransient && transientRetries < 1)
                {
                    transientRetries++;
                    var retrySeconds = response.Headers.RetryAfter?.Delta is { } delta
                        ? Math.Clamp((int)Math.Ceiling(delta.TotalSeconds), 1, 5)
                        : 2;
                    onStreamProgress?.Invoke($"Rate limited ({statusCode}), retrying in {retrySeconds}s...");
                    await Task.Delay(TimeSpan.FromSeconds(retrySeconds), cancellationToken);
                    continue;
                }

                if (hasImages &&
                    statusCode is (int)HttpStatusCode.BadRequest or 422 &&
                    endpoint.Host.EndsWith("nvidia.com", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(activeModel, DefaultNvidiaVisionModel, StringComparison.OrdinalIgnoreCase) &&
                    (responseBody.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
                     responseBody.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                     responseBody.Contains("vision", StringComparison.OrdinalIgnoreCase)))
                {
                    activeModel = DefaultNvidiaVisionModel;
                    useThinkingKwargs = false;
                    effectiveMaxTokens = Math.Min(maxTokens, VisionMaxTokens);
                    onStreamProgress?.Invoke($"Routing image via {DefaultNvidiaVisionModel}...");
                    continue;
                }

                if (useStreamUsage &&
                    statusCode is (int)HttpStatusCode.BadRequest or 422 &&
                    responseBody.Contains("stream_options", StringComparison.OrdinalIgnoreCase))
                {
                    useStreamUsage = false;
                    continue;
                }

                var supportsThinkingRetry = useThinkingKwargs &&
                                            statusCode is (int)HttpStatusCode.BadRequest or 422 &&
                                            responseBody.Contains("chat_template_kwargs", StringComparison.OrdinalIgnoreCase);
                if (supportsThinkingRetry)
                {
                    useThinkingKwargs = false;
                    continue;
                }

                var supportsToolRetry = useTools &&
                                        statusCode is (int)HttpStatusCode.BadRequest or 422 &&
                                        (responseBody.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
                                         responseBody.Contains("function", StringComparison.OrdinalIgnoreCase) ||
                                         (forceTextOnly && responseBody.Contains("none", StringComparison.OrdinalIgnoreCase)));
                if (supportsToolRetry)
                {
                    useTools = false;
                    continue;
                }

                var errorMessage = $"OpenAI-compatible API returned {statusCode} ({response.ReasonPhrase}): {ReadErrorMessage(responseBody)}";
                if (hasImages &&
                    statusCode is (int)HttpStatusCode.BadRequest or 422 &&
                    (responseBody.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                     responseBody.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                     responseBody.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
                     responseBody.Contains("string", StringComparison.OrdinalIgnoreCase)))
                {
                    errorMessage += " \u2014 This model may be text-only; switch to a vision model in Settings (e.g. nvidia/nemotron-3.5-super-vl-120b-a12b).";
                }

                throw new HttpRequestException(
                    errorMessage,
                    null,
                    response.StatusCode);
            }
        }

        throw new HttpRequestException("API request exceeded retry attempts.");
    }

    private async Task<AiCompletion?> TryCompleteViaOllamaNativeAsync(
        AiProviderSettings settings,
        IReadOnlyList<AiMessage> messages,
        bool includeTools,
        CancellationToken cancellationToken,
        int maxTokens,
        bool? enableThinking,
        Action<string>? onStreamProgress,
        Action<string>? onPartialContent,
        Action<int>? onApproximateOutputTokens)
    {
        var endpoint = BuildOllamaNativeEndpoint(settings.EffectiveBaseUrl, "/api/chat");
        var hasImages = messages.Any(m => m.Images is { Count: > 0 });
        var activeModel = settings.EffectiveModel.Trim();
        var activeApiKey = settings.EffectiveApiKey;
        var effectiveMaxTokens = hasImages ? Math.Min(maxTokens, VisionMaxTokens) : maxTokens;
        var useTools = includeTools;
        bool? thinkParam = enableThinking == false ? false : null;
        var transientRetries = 0;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var requestBody = new JsonObject
            {
                ["model"] = activeModel,
                ["messages"] = BuildOllamaMessages(messages),
                ["stream"] = true,
                ["keep_alive"] = "60m",
                ["options"] = new JsonObject
                {
                    ["temperature"] = 0.2,
                    ["num_predict"] = Math.Min(effectiveMaxTokens, 4096),
                    ["num_ctx"] = ComputeOllamaNumCtx(messages, useTools)
                }
            };
            if (thinkParam.HasValue)
            {
                requestBody["think"] = thinkParam.Value;
            }
            if (useTools)
            {
                requestBody["tools"] = JsonNode.Parse(ToolDefinitions);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/x-ndjson"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            ApplyRequestHeaders(request, endpoint, activeApiKey);

            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerCts.CancelAfter(OllamaInitialResponseTimeout);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    headerCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Timed out after {(int)OllamaInitialResponseTimeout.TotalSeconds}s waiting for {activeModel} to start responding.");
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    return await ParseOllamaChatStreamAsync(
                        responseStream,
                        onStreamProgress,
                        OllamaStreamChunkTimeout,
                        cancellationToken,
                        onPartialContent,
                        onApproximateOutputTokens);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                var statusCode = (int)response.StatusCode;
                string responseBody;
                try
                {
                    responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    responseBody = string.Empty;
                }

                var isTransient = statusCode is (int)HttpStatusCode.TooManyRequests or (int)HttpStatusCode.ServiceUnavailable or 502 or 504;
                if (isTransient && transientRetries < 1)
                {
                    transientRetries++;
                    var retrySeconds = response.Headers.RetryAfter?.Delta is { } delta
                        ? Math.Clamp((int)Math.Ceiling(delta.TotalSeconds), 1, 5)
                        : 2;
                    onStreamProgress?.Invoke($"Rate limited ({statusCode}), retrying in {retrySeconds}s...");
                    await Task.Delay(TimeSpan.FromSeconds(retrySeconds), cancellationToken);
                    continue;
                }

                if (thinkParam.HasValue &&
                    statusCode is (int)HttpStatusCode.BadRequest or 422 &&
                    responseBody.Contains("think", StringComparison.OrdinalIgnoreCase))
                {
                    thinkParam = null;
                    continue;
                }

                if (useTools &&
                    statusCode is (int)HttpStatusCode.BadRequest or 422 &&
                    (responseBody.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
                     responseBody.Contains("function", StringComparison.OrdinalIgnoreCase)))
                {
                    useTools = false;
                    continue;
                }

                throw new HttpRequestException(
                    $"Ollama API returned {statusCode} ({response.ReasonPhrase}): {ReadErrorMessage(responseBody)}",
                    null,
                    response.StatusCode);
            }
        }

        throw new HttpRequestException("Ollama API request exceeded retry attempts.");
    }

    internal static async Task<AiCompletion> ParseOllamaChatStreamAsync(
        Stream stream,
        Action<string>? onStreamProgress,
        TimeSpan chunkTimeout,
        CancellationToken cancellationToken,
        Action<string>? onPartialContent = null,
        Action<int>? onApproximateOutputTokens = null)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var toolCalls = new List<AiToolCall>();
        var promptTokens = 0;
        var completionTokens = 0;
        var lastReportTicks = 0L;
        var streamState = new StreamThrottleState();

        void ReportProgress(string status, bool force = false)
        {
            if (onStreamProgress is null)
            {
                return;
            }
            var now = Environment.TickCount64;
            if (!force && now - lastReportTicks < 200)
            {
                return;
            }
            lastReportTicks = now;
            onStreamProgress(status);
        }

        while (true)
        {
            string? line;
            using (var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                chunkCts.CancelAfter(chunkTimeout);
                try
                {
                    line = await reader.ReadLineAsync(chunkCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Stream stalled for over {(int)chunkTimeout.TotalSeconds}s while waiting for model tokens.");
                }
            }

            if (line is null)
            {
                break;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            if (trimmed.StartsWith("data:", StringComparison.Ordinal))
            {
                trimmed = trimmed[5..].TrimStart();
                if (trimmed.Length == 0 || trimmed == "[DONE]")
                {
                    continue;
                }
            }

            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var errorEl))
            {
                var errorText = errorEl.ValueKind == JsonValueKind.String
                    ? errorEl.GetString()
                    : errorEl.GetRawText();
                throw new HttpRequestException($"Ollama API error: {errorText}");
            }

            if (root.TryGetProperty("prompt_eval_count", out var promptEl) && promptEl.TryGetInt32(out var pt))
            {
                promptTokens = pt;
            }
            if (root.TryGetProperty("eval_count", out var compEl) && compEl.TryGetInt32(out var ctVal))
            {
                completionTokens = ctVal;
            }

            if (root.TryGetProperty("message", out var messageEl) && messageEl.ValueKind == JsonValueKind.Object)
            {
                if (messageEl.TryGetProperty("thinking", out var thinkingEl) && thinkingEl.ValueKind == JsonValueKind.String)
                {
                    var thinkingChunk = thinkingEl.GetString();
                    if (!string.IsNullOrEmpty(thinkingChunk))
                    {
                        reasoningBuilder.Append(thinkingChunk);
                        ReportProgress($"Thinking... (~{Math.Max(1, reasoningBuilder.Length / 4)} tok)");
                        EmitStreamSnapshot(contentBuilder, reasoningBuilder, completionTokens, onPartialContent, onApproximateOutputTokens, ref streamState);
                    }
                }

                if (messageEl.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
                {
                    var contentChunk = contentEl.GetString();
                    if (!string.IsNullOrEmpty(contentChunk))
                    {
                        contentBuilder.Append(contentChunk);
                        var rawSoFar = contentBuilder.ToString();
                        var inThinkTag = rawSoFar.Contains("<think>", StringComparison.OrdinalIgnoreCase) &&
                                         !rawSoFar.Contains("</think>", StringComparison.OrdinalIgnoreCase);
                        ReportProgress(inThinkTag
                            ? $"Thinking... (~{Math.Max(1, contentBuilder.Length / 4)} tok)"
                            : $"Generating reply... (~{Math.Max(1, contentBuilder.Length / 4)} tok)");
                        EmitStreamSnapshot(contentBuilder, reasoningBuilder, completionTokens, onPartialContent, onApproximateOutputTokens, ref streamState);
                    }
                }

                if (messageEl.TryGetProperty("tool_calls", out var toolCallsEl) && toolCallsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in toolCallsEl.EnumerateArray())
                    {
                        if (!item.TryGetProperty("function", out var fnEl) || fnEl.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }
                        var name = fnEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                            ? nameEl.GetString() ?? string.Empty
                            : string.Empty;
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            continue;
                        }

                        var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                            ? idEl.GetString()
                            : null;
                        var argsJson = "{}";
                        if (fnEl.TryGetProperty("arguments", out var argsEl))
                        {
                            if (argsEl.ValueKind == JsonValueKind.Object)
                            {
                                argsJson = argsEl.GetRawText();
                            }
                            else if (argsEl.ValueKind == JsonValueKind.String)
                            {
                                argsJson = argsEl.GetString() ?? "{}";
                            }
                        }

                        toolCalls.Add(new AiToolCall(
                            string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id,
                            name,
                            argsJson));
                        ReportProgress($"Preparing {name}...", force: true);
                    }
                }
            }

            if (root.TryGetProperty("done", out var doneEl) &&
                doneEl.ValueKind == JsonValueKind.True)
            {
                break;
            }
        }

        var finalContent = NormalizeAssistantContent(
            contentBuilder.ToString(),
            toolCalls.Count == 0 ? reasoningBuilder.ToString() : null);

        return new AiCompletion(finalContent, toolCalls, promptTokens, completionTokens);
    }

    internal static async Task<AiCompletion> ParseSseStreamAsync(
        Stream stream,
        Action<string>? onStreamProgress,
        TimeSpan chunkTimeout,
        CancellationToken cancellationToken,
        Action<string>? onPartialContent = null,
        Action<int>? onApproximateOutputTokens = null)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var toolCallsMap = new SortedDictionary<int, ToolCallAccumulator>();
        var promptTokens = 0;
        var completionTokens = 0;
        var lastReportTicks = 0L;
        var streamState = new StreamThrottleState();

        void ReportProgress(string status, bool force = false)
        {
            if (onStreamProgress is null)
            {
                return;
            }
            var now = Environment.TickCount64;
            if (!force && now - lastReportTicks < 200)
            {
                return;
            }
            lastReportTicks = now;
            onStreamProgress(status);
        }

        while (true)
        {
            string? line;
            using (var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                chunkCts.CancelAfter(chunkTimeout);
                try
                {
                    line = await reader.ReadLineAsync(chunkCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Stream stalled for over {(int)chunkTimeout.TotalSeconds}s while waiting for model tokens.");
                }
            }

            if (line is null)
            {
                break;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(':'))
            {
                continue;
            }
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal))
            {
                if (trimmed.StartsWith('{'))
                {
                    // Fallback if a proxy returns plain JSON without an SSE header.
                    var rest = await reader.ReadToEndAsync(cancellationToken);
                    return ParseJsonCompletion(trimmed + rest);
                }
                continue;
            }

            var data = trimmed[5..].TrimStart();
            if (data == "[DONE]")
            {
                break;
            }

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var promptEl) && promptEl.TryGetInt32(out var pt))
                {
                    promptTokens = pt;
                }
                if (usage.TryGetProperty("completion_tokens", out var compEl) && compEl.TryGetInt32(out var ctVal))
                {
                    completionTokens = ctVal;
                }
            }

            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                continue;
            }

            var choice = choices[0];
            if (choice.TryGetProperty("message", out var fullMessage) && fullMessage.ValueKind == JsonValueKind.Object)
            {
                var parsed = ParseChoiceMessage(fullMessage, promptTokens, completionTokens);
                return parsed;
            }

            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if ((delta.TryGetProperty("reasoning_content", out var reasoningDelta) ||
                 delta.TryGetProperty("reasoning", out reasoningDelta)) &&
                reasoningDelta.ValueKind == JsonValueKind.String)
            {
                var chunk = reasoningDelta.GetString();
                if (!string.IsNullOrEmpty(chunk))
                {
                    reasoningBuilder.Append(chunk);
                    ReportProgress($"Thinking... (~{Math.Max(1, reasoningBuilder.Length / 4)} tok)");
                    EmitStreamSnapshot(contentBuilder, reasoningBuilder, completionTokens, onPartialContent, onApproximateOutputTokens, ref streamState);
                }
            }

            if (delta.TryGetProperty("content", out var contentDelta))
            {
                var chunk = ExtractDeltaText(contentDelta);
                if (!string.IsNullOrEmpty(chunk))
                {
                    contentBuilder.Append(chunk);
                    var rawSoFar = contentBuilder.ToString();
                    var inThinkTag = rawSoFar.Contains("<think>", StringComparison.OrdinalIgnoreCase) &&
                                     !rawSoFar.Contains("</think>", StringComparison.OrdinalIgnoreCase);
                    ReportProgress(inThinkTag
                        ? $"Thinking... (~{Math.Max(1, contentBuilder.Length / 4)} tok)"
                        : $"Generating reply... (~{Math.Max(1, contentBuilder.Length / 4)} tok)");
                    EmitStreamSnapshot(contentBuilder, reasoningBuilder, completionTokens, onPartialContent, onApproximateOutputTokens, ref streamState);
                }
            }

            if (delta.TryGetProperty("tool_calls", out var toolCallsDelta) &&
                toolCallsDelta.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in toolCallsDelta.EnumerateArray())
                {
                    var index = item.TryGetProperty("index", out var indexEl) && indexEl.TryGetInt32(out var idx)
                        ? idx
                        : 0;
                    if (!toolCallsMap.TryGetValue(index, out var acc))
                    {
                        acc = new ToolCallAccumulator();
                        toolCallsMap[index] = acc;
                    }
                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        var idPart = idEl.GetString();
                        if (!string.IsNullOrEmpty(idPart))
                        {
                            acc.Id = idPart;
                        }
                    }
                    if (item.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                    {
                        if (fnEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                        {
                            acc.Name.Append(nameEl.GetString());
                            ReportProgress($"Preparing {acc.Name}...", force: true);
                        }
                        if (fnEl.TryGetProperty("arguments", out var argsEl))
                        {
                            if (argsEl.ValueKind == JsonValueKind.String)
                            {
                                acc.Arguments.Append(argsEl.GetString());
                            }
                            else if (argsEl.ValueKind == JsonValueKind.Object)
                            {
                                acc.Arguments.Append(argsEl.GetRawText());
                            }
                        }
                    }
                }
            }
        }

        var toolCalls = toolCallsMap.Values
            .Select(acc => new AiToolCall(
                string.IsNullOrWhiteSpace(acc.Id) ? Guid.NewGuid().ToString("N") : acc.Id,
                acc.Name.ToString(),
                acc.Arguments.Length > 0 ? acc.Arguments.ToString() : "{}"))
            .Where(tc => !string.IsNullOrWhiteSpace(tc.Name))
            .ToList();

        var finalContent = NormalizeAssistantContent(
            contentBuilder.ToString(),
            toolCalls.Count == 0 ? reasoningBuilder.ToString() : null);

        return new AiCompletion(finalContent, toolCalls, promptTokens, completionTokens);
    }

    private static AiCompletion ParseJsonCompletion(string responseBody)
    {
        using var document = JsonDocument.Parse(responseBody);
        var choice = document.RootElement.GetProperty("choices")[0];
        var assistant = choice.GetProperty("message");

        var promptTokens = 0;
        var completionTokens = 0;
        if (document.RootElement.TryGetProperty("usage", out var usage))
        {
            if (usage.TryGetProperty("prompt_tokens", out var promptElement))
            {
                promptTokens = promptElement.GetInt32();
            }
            if (usage.TryGetProperty("completion_tokens", out var completionElement))
            {
                completionTokens = completionElement.GetInt32();
            }
        }

        return ParseChoiceMessage(assistant, promptTokens, completionTokens);
    }

    private static AiCompletion ParseChoiceMessage(JsonElement assistant, int promptTokens, int completionTokens)
    {
        var content = ExtractMessageContent(assistant);

        var toolCalls = new List<AiToolCall>();
        if (assistant.TryGetProperty("tool_calls", out var toolCallsElement) &&
            toolCallsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in toolCallsElement.EnumerateArray())
            {
                var function = call.GetProperty("function");
                var arguments = function.GetProperty("arguments");
                toolCalls.Add(new AiToolCall(
                    call.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N"),
                    function.GetProperty("name").GetString() ?? string.Empty,
                    arguments.ValueKind == JsonValueKind.String
                        ? arguments.GetString() ?? "{}"
                        : arguments.GetRawText()));
            }
        }

        return new AiCompletion(content, toolCalls, promptTokens, completionTokens);
    }

    private static string? ExtractDeltaText(JsonElement contentElement)
    {
        if (contentElement.ValueKind == JsonValueKind.String)
        {
            return contentElement.GetString();
        }
        if (contentElement.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in contentElement.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var textElement) &&
                    textElement.ValueKind == JsonValueKind.String)
                {
                    sb.Append(textElement.GetString());
                }
            }
            return sb.ToString();
        }
        return null;
    }

    internal static string? ExtractVisibleStreamingContent(string? rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return null;
        }

        var openThink = rawContent.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (openThink >= 0)
        {
            var closeThink = rawContent.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (closeThink < openThink)
            {
                return null;
            }

            var afterThink = rawContent[(closeThink + "</think>".Length)..].TrimStart();
            return string.IsNullOrWhiteSpace(afterThink) ? null : afterThink;
        }

        return rawContent;
    }

    private struct StreamThrottleState
    {
        public long TokenTicks;
        public long ContentTicks;
    }

    private static void EmitStreamSnapshot(
        StringBuilder contentBuilder,
        StringBuilder reasoningBuilder,
        int completionTokens,
        Action<string>? onPartialContent,
        Action<int>? onApproximateOutputTokens,
        ref StreamThrottleState state)
    {
        if (onPartialContent is null && onApproximateOutputTokens is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        var totalChars = reasoningBuilder.Length + contentBuilder.Length;
        if (totalChars > 0 && onApproximateOutputTokens is not null && now - state.TokenTicks >= 120)
        {
            state.TokenTicks = now;
            var approxTokens = completionTokens > 0 ? completionTokens : Math.Max(1, totalChars / 4);
            onApproximateOutputTokens(approxTokens);
        }

        if (contentBuilder.Length > 0 && onPartialContent is not null && now - state.ContentTicks >= 120)
        {
            var visible = ExtractVisibleStreamingContent(contentBuilder.ToString());
            if (!string.IsNullOrWhiteSpace(visible))
            {
                state.ContentTicks = now;
                onPartialContent(visible);
            }
        }
    }

    private static string? NormalizeAssistantContent(string? raw, string? reasoningFallback)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var closeThinkIndex = raw.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (closeThinkIndex >= 0)
            {
                var afterThink = raw[(closeThinkIndex + "</think>".Length)..].Trim();
                if (!string.IsNullOrWhiteSpace(afterThink))
                {
                    return afterThink;
                }
            }
            return raw;
        }

        if (!string.IsNullOrWhiteSpace(reasoningFallback))
        {
            return reasoningFallback.Trim();
        }

        return null;
    }

    private sealed class ToolCallAccumulator
    {
        public string Id { get; set; } = string.Empty;
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    public async Task<float[]?> CreateEmbeddingAsync(
        AiProviderSettings settings,
        string text,
        bool isQuery,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.EmbeddingModel) || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (settings.ProviderKind == AiProviderKind.Ollama &&
            settings.EmbeddingModel.Trim().StartsWith("nvidia/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var endpoint = BuildEndpoint(settings.EffectiveBaseUrl, "/embeddings");
            var model = settings.EmbeddingModel.Trim();
            var inputText = text.Length > 8000 ? text[..8000] : text;

            var requestBody = new JsonObject
            {
                ["model"] = model,
                ["input"] = new JsonArray(inputText)
            };

            if (endpoint.Host.EndsWith("nvidia.com", StringComparison.OrdinalIgnoreCase) ||
                model.StartsWith("nvidia/", StringComparison.OrdinalIgnoreCase))
            {
                requestBody["input_type"] = isQuery ? "query" : "passage";
                requestBody["truncate"] = "END";
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json")
            };
            ApplyRequestHeaders(request, endpoint, settings.EffectiveApiKey);

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("data", out var dataElement) ||
                dataElement.ValueKind != JsonValueKind.Array ||
                dataElement.GetArrayLength() == 0)
            {
                return null;
            }

            var embeddingElement = dataElement[0].GetProperty("embedding");
            if (embeddingElement.ValueKind != JsonValueKind.Array || embeddingElement.GetArrayLength() == 0)
            {
                return null;
            }

            var raw = new float[embeddingElement.GetArrayLength()];
            var index = 0;
            foreach (var item in embeddingElement.EnumerateArray())
            {
                raw[index++] = item.GetSingle();
            }

            return NormalizeToTargetDimensions(raw);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall back gracefully to keyword-only search if embedding generation is unavailable.
            return null;
        }
    }

    public static float[] NormalizeToTargetDimensions(ReadOnlySpan<float> source)
    {
        var copyCount = Math.Min(source.Length, TargetEmbeddingDimensions);
        var result = new float[TargetEmbeddingDimensions];
        double normSq = 0;
        for (var i = 0; i < copyCount; i++)
        {
            var value = source[i];
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                value = 0f;
            }
            result[i] = value;
            normSq += (double)value * value;
        }

        if (normSq > 0)
        {
            var invNorm = (float)(1.0 / Math.Sqrt(normSq));
            for (var i = 0; i < copyCount; i++)
            {
                result[i] *= invNorm;
            }
        }

        return result;
    }

    public static string? ExtractMessageContent(JsonElement assistant)
    {
        string? raw = null;
        if (assistant.TryGetProperty("content", out var contentElement))
        {
            if (contentElement.ValueKind == JsonValueKind.String)
            {
                raw = contentElement.GetString();
            }
            else if (contentElement.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in contentElement.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("text", out var textElement) &&
                        textElement.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(textElement.GetString());
                    }
                }
                raw = sb.ToString();
            }
        }

        if (!string.IsNullOrWhiteSpace(raw))
        {
            var closeThinkIndex = raw.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (closeThinkIndex >= 0)
            {
                var afterThink = raw[(closeThinkIndex + "</think>".Length)..].Trim();
                if (!string.IsNullOrWhiteSpace(afterThink))
                {
                    return afterThink;
                }
            }
            return raw;
        }

        if ((assistant.TryGetProperty("reasoning_content", out var reasoningElement) ||
             assistant.TryGetProperty("reasoning", out reasoningElement)) &&
            reasoningElement.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(reasoningElement.GetString()))
        {
            return reasoningElement.GetString()!.Trim();
        }

        return null;
    }

    internal static JsonArray BuildMessages(IReadOnlyList<AiMessage> messages)
    {
        var result = new JsonArray();
        foreach (var source in messages)
        {
            var message = new JsonObject { ["role"] = source.Role };
            if (source.Images is { Count: > 0 })
            {
                var contentParts = new JsonArray();
                if (!string.IsNullOrWhiteSpace(source.Content))
                {
                    contentParts.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = source.Content
                    });
                }
                foreach (var image in source.Images)
                {
                    contentParts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = image.DataUrl
                        }
                    });
                }
                message["content"] = contentParts;
            }
            else if (source.Content is not null)
            {
                message["content"] = source.Content;
            }
            if (source.ToolCallId is not null)
            {
                message["tool_call_id"] = source.ToolCallId;
            }
            if (source.Name is not null)
            {
                message["name"] = source.Name;
            }
            if (source.ToolCallsJson is not null)
            {
                message["tool_calls"] = JsonNode.Parse(source.ToolCallsJson);
            }
            result.Add(message);
        }
        return result;
    }

    internal static int ComputeOllamaNumCtx(IReadOnlyList<AiMessage> messages, bool includeTools)
    {
        var totalChars = includeTools ? 6000 : 0;
        foreach (var message in messages)
        {
            totalChars += message.Content?.Length ?? 0;
            totalChars += message.ToolCallsJson?.Length ?? 0;
        }

        var estimatedTokens = (totalChars / 3) + 4096;
        if (estimatedTokens <= 16384)
        {
            return 16384;
        }
        if (estimatedTokens <= 32768)
        {
            return 32768;
        }
        return 65536;
    }

    internal static JsonArray BuildOllamaMessages(IReadOnlyList<AiMessage> messages)
    {
        var result = new JsonArray();
        foreach (var source in messages)
        {
            var message = new JsonObject
            {
                ["role"] = source.Role,
                ["content"] = source.Content ?? string.Empty
            };

            if (source.Images is { Count: > 0 })
            {
                var imageArray = new JsonArray();
                foreach (var image in source.Images)
                {
                    var raw = image.DataUrl;
                    var commaIdx = raw.IndexOf(',');
                    if (commaIdx >= 0 && commaIdx + 1 < raw.Length)
                    {
                        raw = raw[(commaIdx + 1)..];
                    }
                    imageArray.Add(raw);
                }
                message["images"] = imageArray;
            }

            if (string.Equals(source.Role, "tool", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(source.Name))
            {
                message["tool_name"] = source.Name;
            }

            if (!string.IsNullOrWhiteSpace(source.ToolCallsJson))
            {
                if (JsonNode.Parse(source.ToolCallsJson) is JsonArray parsedCalls)
                {
                    foreach (var callNode in parsedCalls)
                    {
                        if (callNode is JsonObject callObj &&
                            callObj["function"] is JsonObject fnObj)
                        {
                            var argsNode = fnObj["arguments"];
                            if (argsNode is JsonObject)
                            {
                                continue;
                            }

                            JsonObject parsedArgs;
                            if (argsNode is JsonValue argsValue && argsValue.TryGetValue<string>(out var rawArgs))
                            {
                                try
                                {
                                    parsedArgs = JsonNode.Parse(rawArgs) as JsonObject ?? new JsonObject();
                                }
                                catch (JsonException)
                                {
                                    parsedArgs = new JsonObject();
                                }
                            }
                            else
                            {
                                parsedArgs = new JsonObject();
                            }

                            fnObj["arguments"] = parsedArgs;
                        }
                    }

                    message["tool_calls"] = parsedCalls;
                }
            }

            result.Add(message);
        }
        return result;
    }

    private static Uri ValidateBaseUri(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var baseUri))
        {
            throw new InvalidOperationException("Set a valid absolute API base URL in AI Builder settings.");
        }
        if (baseUri.Query.Length > 0 || baseUri.Fragment.Length > 0)
        {
            throw new InvalidOperationException("The API base URL must not include a query string or fragment.");
        }

        var isLocalHttp = baseUri.Scheme == Uri.UriSchemeHttp &&
                          (baseUri.IsLoopback ||
                           string.Equals(baseUri.Host, "localhost", StringComparison.OrdinalIgnoreCase));
        if (baseUri.Scheme != Uri.UriSchemeHttps && !isLocalHttp)
        {
            throw new InvalidOperationException("Use HTTPS for remote APIs. HTTP is allowed only for a local endpoint.");
        }

        if (baseUri.Scheme != Uri.UriSchemeHttp &&
            baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("The API base URL must use HTTP or HTTPS.");
        }

        return baseUri;
    }

    internal static Uri BuildOllamaNativeEndpoint(string baseUrl, string nativePath)
    {
        var baseUri = ValidateBaseUri(baseUrl);
        var root = baseUri.AbsoluteUri.TrimEnd('/');
        var path = baseUri.AbsolutePath.TrimEnd('/');

        string[] suffixes = ["/v1/chat/completions", "/chat/completions", "/api/chat", "/v1"];
        foreach (var suffix in suffixes)
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                root = root[..^suffix.Length];
                break;
            }
        }

        return new Uri($"{root}{nativePath}");
    }

    private static void ApplyRequestHeaders(HttpRequestMessage request, Uri endpoint, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }
        request.Headers.UserAgent.TryParseAdd("AIIDE/0.1");
        if (endpoint.Host.Contains("ngrok", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.TryAddWithoutValidation("ngrok-skip-browser-warning", "true");
        }
    }

    internal static Uri BuildEndpoint(string baseUrl, string suffixPath)
    {
        var baseUri = ValidateBaseUri(baseUrl);

        var root = baseUri.AbsoluteUri.TrimEnd('/');
        var path = baseUri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            root = root[..^"/chat/completions".Length];
            return new Uri($"{root}{suffixPath}");
        }
        if (string.IsNullOrEmpty(path))
        {
            return new Uri($"{root}/v1{suffixPath}");
        }

        return new Uri($"{root}{suffixPath}");
    }

    private static string ReadErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var message))
                {
                    return message.GetString() ?? "Request failed.";
                }
                return error.ToString();
            }
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(body) ? "Request failed." : body;
        }
        return string.IsNullOrWhiteSpace(body) ? "Request failed." : body;
    }
}
