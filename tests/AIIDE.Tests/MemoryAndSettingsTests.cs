namespace AIIDE.Tests;

public sealed class MemoryAndSettingsTests
{
    [Fact]
    public async Task WorkspaceIdentity_NormalizesHttpsAndSshGitRemotesIdentically()
    {
        using var temp = new TempDirectoryScope();
        var repoHttps = temp.SubPath("repoHttps");
        var repoSsh = temp.SubPath("repoSsh");
        Directory.CreateDirectory(Path.Combine(repoHttps, ".git"));
        Directory.CreateDirectory(Path.Combine(repoSsh, ".git"));

        await File.WriteAllTextAsync(
            Path.Combine(repoHttps, ".git", "config"),
            "[remote \"origin\"]\n\turl = https://github.com/acme/sample-app.git\n");
        await File.WriteAllTextAsync(
            Path.Combine(repoSsh, ".git", "config"),
            "[remote \"origin\"]\n\turl = git@github.com:acme/sample-app\n");

        var (keyHttps, nameHttps) = WorkspaceIdentity.Compute(repoHttps);
        var (keySsh, _) = WorkspaceIdentity.Compute(repoSsh);

        Assert.Equal(keyHttps, keySsh);
        Assert.Equal("repoHttps", nameHttps);
    }

    [Fact]
    public void WorkspaceIdentity_UsesDeterministicPathHashWithoutGit()
    {
        using var temp = new TempDirectoryScope();
        var plainFolder = temp.SubPath("plainFolder");
        Directory.CreateDirectory(plainFolder);

        var (key1, name1) = WorkspaceIdentity.Compute(plainFolder);
        var (key2, _) = WorkspaceIdentity.Compute(plainFolder);

        Assert.Equal(key1, key2);
        Assert.Equal("plainFolder", name1);
    }

    [Fact]
    public async Task ProjectRulesLoader_LoadsAgentsMdAndDotRules()
    {
        using var temp = new TempDirectoryScope();
        await File.WriteAllTextAsync(temp.SubPath("AGENTS.md"), "# Repo Rules\nAlways write tests.\n");
        await File.WriteAllTextAsync(temp.SubPath(".rules"), "Use file-scoped namespaces.\n");

        var rules = await ProjectRulesLoader.LoadAsync(temp.RootPath);

        Assert.Equal(2, rules.Count);
        Assert.Equal("AGENTS.md", rules[0].RelativePath);
        Assert.Equal(".rules", rules[1].RelativePath);
    }

    [Fact]
    public async Task AiMemoryStore_HybridSearchRanksLexicalAndVectorMatchFirst()
    {
        using var temp = new TempDirectoryScope();
        var store = new AiMemoryStore(temp.SubPath("memory.db"));
        await store.InitializeAsync();

        var (workspaceKey, workspaceName) = WorkspaceIdentity.Compute(temp.RootPath);

        var vecTarget = new float[1024];
        vecTarget[0] = 1.0f;
        vecTarget = NvidiaChatClient.NormalizeToTargetDimensions(vecTarget);

        var vecOther = new float[1024];
        vecOther[1] = 1.0f;
        vecOther = NvidiaChatClient.NormalizeToTargetDimensions(vecOther);

        await store.UpsertSemanticMemoryAsync(new SemanticMemoryEntry(
            "mem-both", workspaceKey, workspaceName, "architecture",
            "Hybrid RRF Retrieval Strategy",
            "AIIDE uses SQLite FTS5 plus Supabase pgvector hybrid search.",
            ["search", "architecture"], "deepseek-v4", "nv-embed", vecTarget,
            DateTimeOffset.UtcNow, DirtySync: true));

        await store.UpsertSemanticMemoryAsync(new SemanticMemoryEntry(
            "mem-lexical-only", workspaceKey, workspaceName, "fact",
            "Legacy Config Note",
            "Older notes on search configuration.",
            ["config"], "qwen-local", "nv-embed", vecOther,
            DateTimeOffset.UtcNow.AddMinutes(-5), DirtySync: true));

        await store.UpsertSemanticMemoryAsync(new SemanticMemoryEntry(
            "mem-global", "global", "Global", "preference",
            "User Editor Preference",
            "Prefer concise diffs and minimal dependencies.",
            ["prefs"], "kimi-k3.1-pro", "nv-embed", vecOther,
            DateTimeOffset.UtcNow.AddMinutes(-10), DirtySync: true));

        var hits = await store.HybridSearchSemanticMemoriesAsync(
            workspaceKey, "Hybrid RRF pgvector", vecTarget, "nv-embed", matchCount: 5);

        Assert.True(hits.Count >= 2);
        Assert.Equal("mem-both", hits[0].ClientId);
    }

    [Fact]
    public async Task AiMemoryStore_EpisodicAndCheckpointLifecycleWorks()
    {
        using var temp = new TempDirectoryScope();
        var store = new AiMemoryStore(temp.SubPath("memory.db"));
        await store.InitializeAsync();

        var (workspaceKey, workspaceName) = WorkspaceIdentity.Compute(temp.RootPath);

        await store.UpsertEpisodicMemoryAsync(new EpisodicMemoryEntry(
            "ep-1", workspaceKey, workspaceName, "error_fix",
            "Fixed SQLite FTS5 syntax error on hyphenated query",
            "FTS5 threw syntax error on '-' token",
            "Tokenized and double-quoted search terms before MATCH",
            ["AiMemoryStore.cs"], "deepseek-v4", DateTimeOffset.UtcNow, DirtySync: true));

        var epHits = await store.SearchEpisodicMemoriesAsync(workspaceKey, "FTS5 hyphenated", 5);
        Assert.Single(epHits);
        Assert.Equal("ep-1", epHits[0].ClientId);

        await store.UpsertTaskCheckpointAsync(new TaskCheckpointEntry(
            "cp-1", workspaceKey, workspaceName, "Implement 4-layer memory", "in_progress",
            ["Step 1 schema"], ["Step 2 client", "Step 3 UI"], ["AiMemoryStore.cs"],
            "Schema ready", "deepseek-v4", DateTimeOffset.UtcNow, DirtySync: true));

        var active = await store.GetActiveCheckpointAsync(workspaceKey);
        Assert.NotNull(active);
        Assert.Equal("cp-1", active!.ClientId);
        Assert.Equal("in_progress", active.Status);

        await store.UpsertTaskCheckpointAsync(active with { Status = "completed", UpdatedUtc = DateTimeOffset.UtcNow });
        Assert.Null(await store.GetActiveCheckpointAsync(workspaceKey));
    }

    [Fact]
    public void AiCodingAgent_CompactionBoundaryNeverSplitsToolCalls()
    {
        var messages = new List<StoredAiMessage>
        {
            new(1, new AiMessage("user", "u1")),
            new(2, new AiMessage("assistant", null, ToolCallsJson: "[{\"id\":\"1\"}]")),
            new(3, new AiMessage("tool", "t1", ToolCallId: "1", Name: "read_workspace_file")),
            new(4, new AiMessage("assistant", "a1")),
            new(5, new AiMessage("user", "u2")),
            new(6, new AiMessage("assistant", null, ToolCallsJson: "[{\"id\":\"2\"}]")),
            new(7, new AiMessage("tool", "t2", ToolCallId: "2", Name: "search_workspace")),
            new(8, new AiMessage("assistant", "a2")),
            new(9, new AiMessage("user", "u3")),
            new(10, new AiMessage("assistant", "a3"))
        };

        var cutIndex = AiCodingAgent.FindSafeCompactionBoundary(messages, minKeepTail: 4);

        Assert.True(cutIndex > 0);
        Assert.Equal("user", messages[cutIndex].Message.Role);
    }

    [Fact]
    public void AiCodingAgent_TrimHistoryBridgesDanglingToolBeforeNextUserTurn()
    {
        var dangling = new List<AiMessage>
        {
            new("user", "q1"),
            new("assistant", null, ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"search_workspace\",\"arguments\":\"{}\"}}]"),
            new("tool", "res", ToolCallId: "c1", Name: "search_workspace"),
            new("user", "q2")
        };

        var repaired = AiCodingAgent.TrimHistory(dangling);
        Assert.Equal(5, repaired.Count);
        Assert.Equal(["user", "assistant", "tool", "assistant", "user"], repaired.Select(m => m.Role).ToArray());

        var valid = new List<AiMessage>
        {
            new("user", "q1"),
            new("assistant", null, ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"search_workspace\",\"arguments\":\"{}\"}}]"),
            new("tool", "res", ToolCallId: "c1", Name: "search_workspace"),
            new("assistant", "answer"),
            new("user", "q2")
        };

        var unchanged = AiCodingAgent.TrimHistory(valid);
        Assert.Equal(5, unchanged.Count);
        Assert.Equal("answer", unchanged[3].Content);
    }

    [Fact]
    public void AiCodingAgent_TrimHistoryCompactsStaleToolOutputsAndRespectsCharacterBudget()
    {
        var largeToolPayload = new string('x', 40_000);
        var history = new List<AiMessage>
        {
            new("user", "inspect"),
            new("assistant", null, ToolCallsJson: "[{\"id\":\"t1\",\"type\":\"function\",\"function\":{\"name\":\"read_workspace_file\",\"arguments\":\"{\\\"path\\\":\\\"Big.cs\\\"}\"}}]"),
            new("tool", largeToolPayload, ToolCallId: "t1", Name: "read_workspace_file"),
            new("assistant", "done"),
            new("user", "hi")
        };

        var trimmed = AiCodingAgent.TrimHistory(
            history,
            maxCharacters: 32_000,
            maxMessages: 20,
            maxHistoricalToolChars: 1_600);

        Assert.Equal(5, trimmed.Count);
        var toolMessage = trimmed.Single(m => m.Role == "tool");
        Assert.NotNull(toolMessage.Content);
        Assert.True(toolMessage.Content!.Length < 2_000);
        Assert.Contains("earlier turn tool output truncated", toolMessage.Content);
        var totalChars = trimmed.Sum(m => (m.Content?.Length ?? 0) + (m.ToolCallsJson?.Length ?? 0));
        Assert.True(totalChars < 32_000);
    }

    [Fact]
    public async Task AiSettingsStore_GlobalApiKeySurvivesPreferenceSavesAndModeChanges()
    {
        using var temp = new TempDirectoryScope();
        var store = new AiSettingsStore(temp.SubPath("settings"));
        var wsOne = temp.SubPath("ws1");
        var wsTwo = temp.SubPath("ws2");

        var initial = AiProviderSettings.Default with
        {
            ApiKey = "nvapi-test-global-key-1234",
            EditMode = AiEditMode.Auto,
            LastWorkspacePath = wsOne,
            RecentWorkspaces = [wsOne],
            AgentPanelVisible = true
        };
        await store.SaveAsync(initial, clearApiKey: false);

        var prefUpdate = initial with
        {
            ApiKey = string.Empty,
            EditMode = AiEditMode.Review,
            LastWorkspacePath = wsTwo,
            RecentWorkspaces = [wsTwo, wsOne]
        };
        await store.SavePreferencesOnlyAsync(prefUpdate);

        var loaded = await store.LoadAsync();
        Assert.Equal("nvapi-test-global-key-1234", loaded.ApiKey);
        Assert.Equal(wsTwo, loaded.LastWorkspacePath);
        Assert.Equal(new[] { wsTwo, wsOne }, loaded.RecentWorkspaces);
        Assert.Equal(AiEditMode.Review, loaded.EditMode);
        Assert.True(loaded.AgentPanelVisible);
        Assert.Equal("nvapi-test-global-key-1234", await store.ReloadSavedApiKeyAsync());
    }

    [Fact]
    public async Task AiMemoryStore_DeleteMessagesFromIdRewindsMessagesAndStaleSummary()
    {
        using var temp = new TempDirectoryScope();
        var store = new AiMemoryStore(temp.SubPath("memory.db"));
        await store.InitializeAsync();

        var conversationId = await store.GetOrCreateConversationIdAsync(temp.RootPath);
        var id1 = await store.SaveMessageAsync(conversationId, new AiMessage("user", "first"));
        var id2 = await store.SaveMessageAsync(conversationId, new AiMessage("assistant", "reply 1"));
        var id3 = await store.SaveMessageAsync(conversationId, new AiMessage("user", "second"));
        var id4 = await store.SaveMessageAsync(conversationId, new AiMessage("assistant", "reply 2"));

        // Case A: summary extends past id3 -> must be invalidated on rewind from id3
        await store.SaveConversationSummaryAsync(conversationId, "Summary through turn 2", id3);
        await store.DeleteMessagesFromIdAsync(conversationId, id3);

        var remaining = await store.GetRecentStoredMessagesAsync(conversationId);
        Assert.Equal(2, remaining.Count);
        Assert.Equal(new[] { id1, id2 }, remaining.Select(m => m.Id).ToArray());
        Assert.Null(await store.GetConversationSummaryAsync(conversationId));

        // Case B: summary ending strictly before rewind boundary is preserved
        var id5 = await store.SaveMessageAsync(conversationId, new AiMessage("user", "third"));
        await store.SaveConversationSummaryAsync(conversationId, "Summary through turn 1", id2);
        await store.DeleteMessagesFromIdAsync(conversationId, id5);

        var afterPartialRewind = await store.GetRecentStoredMessagesAsync(conversationId);
        Assert.Equal(2, afterPartialRewind.Count);
        var preservedSummary = await store.GetConversationSummaryAsync(conversationId);
        Assert.NotNull(preservedSummary);
        Assert.Equal("Summary through turn 1", preservedSummary!.Summary);
    }

    [Fact]
    public async Task AiSettingsStore_PreservesSeparateNvidiaAndOllamaCredentialsAcrossProviderSwitches()
    {
        using var temp = new TempDirectoryScope();
        var store = new AiSettingsStore(temp.SubPath("settings"));

        var initial = AiProviderSettings.Default with
        {
            ProviderKind = AiProviderKind.Ollama,
            ApiKey = "nvapi-secret-key-9999",
            OllamaBaseUrl = "https://demo-tunnel.ngrok-free.app/v1",
            OllamaModel = "qwen2.5-coder:14b",
            OllamaApiKey = "colab-gateway-token-7777"
        };
        await store.SaveAsync(initial, clearApiKey: false, clearOllamaApiKey: false);

        var switchedBack = initial with
        {
            ProviderKind = AiProviderKind.Nvidia,
            ApiKey = string.Empty,
            OllamaApiKey = string.Empty
        };
        await store.SavePreferencesOnlyAsync(switchedBack);

        var loaded = await store.LoadAsync();
        Assert.Equal(AiProviderKind.Nvidia, loaded.ProviderKind);
        Assert.Equal("nvapi-secret-key-9999", loaded.ApiKey);
        Assert.Equal("https://demo-tunnel.ngrok-free.app/v1", loaded.OllamaBaseUrl);
        Assert.Equal("qwen2.5-coder:14b", loaded.OllamaModel);
        Assert.Equal("colab-gateway-token-7777", loaded.OllamaApiKey);
        Assert.Equal("https://integrate.api.nvidia.com/v1", loaded.EffectiveBaseUrl);

        var asOllama = loaded with { ProviderKind = AiProviderKind.Ollama };
        Assert.Equal("https://demo-tunnel.ngrok-free.app/v1", asOllama.EffectiveBaseUrl);
        Assert.Equal("qwen2.5-coder:14b", asOllama.EffectiveModel);
        Assert.Equal("colab-gateway-token-7777", asOllama.EffectiveApiKey);
    }
}
