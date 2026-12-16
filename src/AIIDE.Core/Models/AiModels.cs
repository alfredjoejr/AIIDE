using System.ComponentModel;

namespace AIIDE.Models;

public enum AiEditMode
{
    Review = 0,
    Auto = 1
}

public enum AiProviderKind
{
    Nvidia = 0,
    Ollama = 1
}

public sealed record AiProviderSettings(
    string BaseUrl,
    string Model,
    string ApiKey,
    string EmbeddingModel = "",
    string SupabaseUrl = AiProviderSettings.DefaultSupabaseUrl,
    string SupabasePublishableKey = AiProviderSettings.DefaultSupabasePublishableKey,
    string SupabaseUserEmail = "",
    string SupabaseAccessToken = "",
    string SupabaseRefreshToken = "",
    AiEditMode EditMode = AiEditMode.Review,
    string LastWorkspacePath = "",
    IReadOnlyList<string>? RecentWorkspaces = null,
    bool AgentPanelVisible = false,
    AiProviderKind ProviderKind = AiProviderKind.Nvidia,
    string OllamaBaseUrl = AiProviderSettings.DefaultOllamaBaseUrl,
    string OllamaModel = AiProviderSettings.DefaultOllamaModel,
    string OllamaApiKey = "")
{
    public const string DefaultOllamaBaseUrl = "http://localhost:11434/v1";
    public const string DefaultOllamaModel = "qwen2.5-coder:7b";
    public const string DefaultSupabaseUrl = "https://jxcbdnncgchplowjwrjg.supabase.co";
    public const string DefaultSupabasePublishableKey = "sb_publishable_eQtSMWjEdc2l3A-0hxe2HA_Mu3TmkqU";

    public static AiProviderSettings Default { get; } = new(
        "https://integrate.api.nvidia.com/v1",
        "nvidia/nemotron-3-ultra-550b-a55b",
        string.Empty,
        string.Empty,
        DefaultSupabaseUrl,
        DefaultSupabasePublishableKey,
        string.Empty,
        string.Empty,
        string.Empty);

    public string EffectiveBaseUrl => ProviderKind == AiProviderKind.Ollama ? OllamaBaseUrl : BaseUrl;
    public string EffectiveModel => ProviderKind == AiProviderKind.Ollama ? OllamaModel : Model;
    public string EffectiveApiKey => ProviderKind == AiProviderKind.Ollama ? OllamaApiKey : ApiKey;

    public bool HasSupabaseSession =>
        !string.IsNullOrWhiteSpace(SupabaseUrl) &&
        !string.IsNullOrWhiteSpace(SupabasePublishableKey) &&
        !string.IsNullOrWhiteSpace(SupabaseAccessToken);
}

public sealed record AiImageAttachment(
    string FileName,
    string MimeType,
    string DataUrl,
    long ByteLength);

public sealed record AiMessage(
    string Role,
    string? Content,
    string? ToolCallId = null,
    string? Name = null,
    string? ToolCallsJson = null,
    int PromptTokens = 0,
    int CompletionTokens = 0,
    IReadOnlyList<AiImageAttachment>? Images = null);

public sealed record StoredAiMessage(long Id, AiMessage Message);

public sealed record AiToolCall(string Id, string Name, string Arguments);

public sealed record AiCompletion(
    string? Content,
    IReadOnlyList<AiToolCall> ToolCalls,
    int PromptTokens,
    int CompletionTokens);

public sealed record PendingFileEdit(
    string RelativePath,
    string FullPath,
    string Summary,
    string? OriginalContent,
    string? OriginalSha256,
    string NewContent,
    bool IsDelete = false,
    bool IsDirectory = false);

public sealed record WorkingMemoryContext(
    string? ActiveTabPath,
    bool ActiveTabDirty,
    string? ActiveTabPreview,
    IReadOnlyList<string> OpenTabSummaries,
    string? RecentTerminalOutput);

public sealed record ProjectRuleDocument(string RelativePath, string Content);

public sealed record ConversationSummary(
    string Summary,
    long SummarizedUpToMessageId,
    DateTimeOffset UpdatedUtc);

public sealed record SemanticMemoryEntry(
    string ClientId,
    string WorkspaceKey,
    string WorkspaceName,
    string Category,
    string Title,
    string Content,
    IReadOnlyList<string> Tags,
    string? SourceModel,
    string? EmbeddingModel,
    float[]? Embedding,
    DateTimeOffset UpdatedUtc,
    bool DirtySync = false,
    double Score = 0.0);

public sealed record EpisodicMemoryEntry(
    string ClientId,
    string WorkspaceKey,
    string WorkspaceName,
    string EventType,
    string Summary,
    string? WhatFailed,
    string? WhatFixedIt,
    IReadOnlyList<string> RelatedFiles,
    string? SourceModel,
    DateTimeOffset CreatedUtc,
    bool DirtySync = false);

public sealed record TaskCheckpointEntry(
    string ClientId,
    string WorkspaceKey,
    string WorkspaceName,
    string TaskTitle,
    string Status,
    IReadOnlyList<string> CompletedSteps,
    IReadOnlyList<string> RemainingSteps,
    IReadOnlyList<string> ActiveFiles,
    string Notes,
    string? SourceModel,
    DateTimeOffset UpdatedUtc,
    bool DirtySync = false);

public sealed class AiChatEntry : INotifyPropertyChanged
{
    private string _content = string.Empty;

    public AiChatEntry()
    {
    }

    public AiChatEntry(
        string roleLabel,
        string content,
        long? storedMessageId = null,
        string? rawPrompt = null,
        IReadOnlyList<AiImageAttachment>? attachments = null)
    {
        RoleLabel = roleLabel;
        _content = content;
        StoredMessageId = storedMessageId;
        RawPrompt = rawPrompt ?? content;
        Attachments = attachments ?? [];
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string RoleLabel { get; set; } = string.Empty;

    public string Content
    {
        get => _content;
        set
        {
            if (string.Equals(_content, value, StringComparison.Ordinal))
            {
                return;
            }
            _content = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Content)));
        }
    }

    public long? StoredMessageId { get; set; }
    public string RawPrompt { get; set; } = string.Empty;
    public IReadOnlyList<AiImageAttachment> Attachments { get; set; } = [];
    public bool CanRevert => string.Equals(RoleLabel, "You", StringComparison.Ordinal);
}
