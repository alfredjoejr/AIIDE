using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace AIIDE.Views;

public sealed partial class MainWindow : Window
{
    private const int MaxPendingImages = 4;
    private const int MaxImageBytes = 5 * 1024 * 1024;
    private readonly List<AiImageAttachment> _pendingImages = [];
    private CancellationTokenSource? _aiTurnCts;
    private bool _revertingTurn;
    private bool _stickChatToBottom = true;
    private bool _forceScrollToBottomPending;
    private bool _programmaticChatScroll;

    private async Task InitializeAiAsync()
    {
        _aiMessages.CollectionChanged += (_, _) => UpdateAiEmptyState();
        UpdateAiEmptyState();

        try
        {
            await _aiMemoryStore.InitializeAsync();
            _aiSettings = await _aiSettingsStore.LoadAsync();
            _aiStorageReady = true;
            AiUsageText.Text = "Ready";
            UpdateEditModeUi();
            UpdateRecentWorkspacesUi();
            UpdateModelStatusText();
            UpdateAiEmptyState();

            if (_aiSettings.AgentPanelVisible)
            {
                SetAgentVisible(true);
            }

            if (string.IsNullOrWhiteSpace(_workspacePath) &&
                !string.IsNullOrWhiteSpace(_aiSettings.LastWorkspacePath) &&
                Directory.Exists(_aiSettings.LastWorkspacePath))
            {
                _pendingTerminalDirectory = _aiSettings.LastWorkspacePath;
            }
        }
        catch (Exception exception)
        {
            SetStatus($"AI storage could not start: {exception.Message}");
            AiUsageText.Text = "AI storage unavailable";
        }
    }

    private async Task RestoreLastWorkspaceOnStartupAsync()
    {
        await _aiInitialization;
        if (!_aiStorageReady || !string.IsNullOrWhiteSpace(_workspacePath))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_aiSettings.LastWorkspacePath) &&
            Directory.Exists(_aiSettings.LastWorkspacePath))
        {
            await OpenWorkspaceFolderAsync(
                _aiSettings.LastWorkspacePath,
                promptOnUnsaved: false,
                persistWorkspace: false,
                isStartupRestore: true);
        }
    }

    private async Task EnsureApiKeyLoadedAsync()
    {
        var updated = _aiSettings;
        if (string.IsNullOrWhiteSpace(updated.ApiKey))
        {
            var savedNvidia = await _aiSettingsStore.ReloadSavedApiKeyAsync();
            if (!string.IsNullOrWhiteSpace(savedNvidia))
            {
                updated = updated with { ApiKey = savedNvidia };
            }
        }
        if (string.IsNullOrWhiteSpace(updated.OllamaApiKey))
        {
            var savedOllama = await _aiSettingsStore.ReloadSavedOllamaApiKeyAsync();
            if (!string.IsNullOrWhiteSpace(savedOllama))
            {
                updated = updated with { OllamaApiKey = savedOllama };
            }
        }
        _aiSettings = updated;
    }

    private async Task PersistPreferencesSilentlyAsync()
    {
        try
        {
            await _aiSettingsStore.SavePreferencesOnlyAsync(_aiSettings);
        }
        catch
        {
            // Keep UI responsive if preference write fails transiently.
        }
    }

    private static string MaskApiKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }
        var trimmed = key.Trim();
        if (trimmed.Length < 10)
        {
            return "\u2022\u2022\u2022\u2022";
        }
        var prefix = trimmed.StartsWith("nvapi-", StringComparison.OrdinalIgnoreCase)
            ? "nvapi-"
            : trimmed[..Math.Min(4, trimmed.Length)];
        return $"{prefix}\u2022\u2022\u2022\u2022{trimmed[^4..]}";
    }

    private async Task OnSupabaseSessionRefreshedAsync(SupabaseAuthSession session)
    {
        await _aiSettingsStore.SaveSupabaseSessionAsync(
            session.AccessToken,
            session.RefreshToken,
            session.UserEmail);
        DispatcherQueue.TryEnqueue(() =>
        {
            _aiSettings = _aiSettings with
            {
                SupabaseAccessToken = session.AccessToken,
                SupabaseRefreshToken = session.RefreshToken,
                SupabaseUserEmail = session.UserEmail
            };
            UpdateModelStatusText();
        });
    }

    private void UpdateModelStatusText(string? syncSuffix = null)
    {
        var modelName = string.IsNullOrWhiteSpace(_aiSettings.EffectiveModel)
            ? "No model"
            : _aiSettings.EffectiveModel;
        var displayName = _aiSettings.ProviderKind == AiProviderKind.Ollama
            ? $"Ollama \u00B7 {modelName}"
            : modelName;
        var backend = _aiSettings.HasSupabaseSession
            ? "SQLite + Supabase"
            : "Local SQLite";
        ModelStatusText.Text = string.IsNullOrWhiteSpace(syncSuffix)
            ? $"{displayName} \u00B7 {backend}"
            : $"{displayName} \u00B7 {syncSuffix}";
        AiModelText.Text = displayName;
    }

    private async Task LoadProjectAiAsync(string workspacePath)
    {
        if (!_aiInitialization.IsCompleted)
        {
            await _aiInitialization;
        }
        if (!_aiStorageReady)
        {
            return;
        }

        await EnsureApiKeyLoadedAsync();
        try
        {
            _aiAgent.SetWorkspace(workspacePath);
            _conversationId = null;
            _aiMessages.Clear();
            _conversationId = await _aiMemoryStore.GetOrCreateConversationIdAsync(workspacePath);
            _projectMemory = await _aiMemoryStore.GetProjectMemoryAsync(workspacePath);

            var history = await _aiMemoryStore.GetRecentStoredMessagesAsync(_conversationId);
            foreach (var stored in history)
            {
                var message = stored.Message;
                if (message.Role == "user" && message.Content is not null)
                {
                    var raw = StripAttachedImageFooter(message.Content);
                    AddAiChatEntry("You", message.Content, stored.Id, raw);
                }
                else if (message.Role == "assistant" &&
                         message.ToolCallsJson is null &&
                         !string.IsNullOrWhiteSpace(message.Content))
                {
                    AddAiChatEntry("AIIDE", message.Content, stored.Id);
                }
            }
            var savedEdit = await _aiMemoryStore.GetPendingEditAsync(workspacePath);
            if (savedEdit is not null)
            {
                _aiAgent.RestorePendingEdit(savedEdit);
            }
            UpdatePendingEditUi(savedEdit);

            await RefreshAiUsageAsync();
            UpdateAiEmptyState();
            UpdateModelStatusText();
            RequestChatScrollToBottom(force: true);
            if (_aiSettings.HasSupabaseSession)
            {
                _ = SyncWorkspaceSilentlyAsync(workspacePath);
            }
        }
        catch (Exception exception)
        {
            SetStatus($"AI project memory could not load: {exception.Message}");
        }
    }

    private async Task SyncWorkspaceSilentlyAsync(string workspacePath)
    {
        if (!_aiStorageReady || !_aiSettings.HasSupabaseSession)
        {
            return;
        }

        try
        {
            var (workspaceKey, _) = WorkspaceIdentity.Compute(workspacePath);
            var syncResult = await _supabaseClient.SyncWorkspaceAsync(
                _aiSettings,
                _aiMemoryStore,
                workspaceKey,
                OnSupabaseSessionRefreshedAsync);
            if (string.Equals(_workspacePath, workspacePath, StringComparison.OrdinalIgnoreCase))
            {
                var pulledTotal = syncResult.PulledSemantic + syncResult.PulledEpisodic + syncResult.PulledCheckpoints;
                DispatcherQueue.TryEnqueue(() =>
                {
                    UpdateModelStatusText(pulledTotal > 0 ? $"Synced ({pulledTotal} pulled)" : "SQLite + Supabase");
                });
                await RefreshAiUsageAsync();
            }
        }
        catch
        {
            // Keep local-first operation uninterrupted if Supabase is offline or unauthenticated.
        }
    }

    private async Task RecordEpisodicTraceAsync(
        string workspacePath,
        string eventType,
        string summary,
        string? whatFailed,
        string? whatFixedIt,
        IReadOnlyList<string> relatedFiles)
    {
        if (!_aiStorageReady)
        {
            return;
        }

        try
        {
            var (workspaceKey, workspaceName) = WorkspaceIdentity.Compute(workspacePath);
            await _aiMemoryStore.UpsertEpisodicMemoryAsync(new EpisodicMemoryEntry(
                WorkspaceIdentity.NewClientId(),
                workspaceKey,
                workspaceName,
                eventType,
                summary,
                whatFailed,
                whatFixedIt,
                relatedFiles,
                _aiSettings.EffectiveModel,
                DateTimeOffset.UtcNow,
                DirtySync: true));
            if (_aiSettings.HasSupabaseSession)
            {
                _ = SyncWorkspaceSilentlyAsync(workspacePath);
            }
        }
        catch
        {
            // Do not disrupt IDE actions if episodic logging fails.
        }
    }

            private void AiBuilderButton_Click(object sender, RoutedEventArgs e)
            {
                SetAgentVisible(!_agentVisible);
            }

            private async void AiSettingsButton_Click(object sender, RoutedEventArgs e)
            {
                await _aiInitialization;
                await EnsureApiKeyLoadedAsync();

                var providerCombo = new ComboBox
                {
                    Header = "AI Provider",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = new[]
                    {
                        "NVIDIA NIM / Build (Cloud API)",
                        "Ollama (Google Colab + ngrok / Localhost)"
                    },
                    SelectedIndex = _aiSettings.ProviderKind == AiProviderKind.Ollama ? 1 : 0
                };

                // --- NVIDIA NIM / Build fields ---
                var baseUrlBox = new TextBox
                {
                    Header = "NVIDIA API base URL",
                    Text = _aiSettings.BaseUrl,
                    PlaceholderText = "https://integrate.api.nvidia.com/v1"
                };
                var modelBox = new TextBox
                {
                    Header = "Chat model (switch anytime \u2014 memory is model-agnostic)",
                    Text = _aiSettings.Model,
                    PlaceholderText = "nvidia/nemotron-3-ultra-550b-a55b"
                };

                Button CreatePresetButton(string label, string modelId, TextBox targetBox)
                {
                    var btn = new Button
                    {
                        Content = label,
                        FontSize = 11,
                        Padding = new Thickness(8, 5, 8, 5),
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    btn.Click += (_, _) => targetBox.Text = modelId;
                    return btn;
                }

                var nvidiaPresetGrid = new Grid
                {
                    ColumnSpacing = 6,
                    RowSpacing = 6,
                    ColumnDefinitions =
                    {
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                    },
                    RowDefinitions =
                    {
                        new RowDefinition { Height = GridLength.Auto },
                        new RowDefinition { Height = GridLength.Auto },
                        new RowDefinition { Height = GridLength.Auto }
                    }
                };
                var nvidiaPresets = new (string Label, string ModelId, int Row, int Col)[]
                {
                    ("nemotron-3-ultra-550b", "nvidia/nemotron-3-ultra-550b-a55b", 0, 0),
                    ("nemotron-3.5-super-vl (Vision)", "nvidia/nemotron-3.5-super-vl-120b-a12b", 0, 1),
                    ("nemotron-3-nano-omni (Vision)", "nvidia/nemotron-3-nano-omni-30b-a3b-reasoning", 1, 0),
                    ("nemotron-3.5-lightning-30b", "nvidia/nemotron-3.5-lightning-30b-a3b", 1, 1),
                    ("nemotron-3.5-bolt-e4b", "nvidia/nemotron-3.5-bolt-e4b", 2, 0)
                };
                foreach (var (label, modelId, row, col) in nvidiaPresets)
                {
                    var btn = CreatePresetButton(label, modelId, modelBox);
                    Grid.SetRow(btn, row);
                    Grid.SetColumn(btn, col);
                    nvidiaPresetGrid.Children.Add(btn);
                }

                var embeddingModelBox = new TextBox
                {
                    Header = "Embedding model (optional, enables pgvector + local vector search)",
                    Text = _aiSettings.EmbeddingModel,
                    PlaceholderText = "e.g. nvidia/nemotron-3.5-embed-1b"
                };
                var apiKeyBox = new PasswordBox
                {
                    Header = "NVIDIA API key / bearer token",
                    PlaceholderText = "Leave blank to keep the saved key"
                };
                var savedKeyLabel = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = string.IsNullOrEmpty(_aiSettings.ApiKey)
                        ? "No NVIDIA API key is saved."
                        : $"Saved globally for all folders ({MaskApiKey(_aiSettings.ApiKey)}). Leave blank above to keep it.",
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        string.IsNullOrEmpty(_aiSettings.ApiKey)
                            ? Windows.UI.Color.FromArgb(255, 160, 160, 160)
                            : Windows.UI.Color.FromArgb(255, 78, 201, 176))
                };
                var clearKeyBox = new CheckBox { Content = "Remove the saved NVIDIA API key" };

                var nvidiaPanel = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        baseUrlBox,
                        modelBox,
                        nvidiaPresetGrid,
                        embeddingModelBox,
                        apiKeyBox,
                        savedKeyLabel,
                        clearKeyBox
                    }
                };

                // --- Ollama (Google Colab + ngrok / Localhost) fields ---
                var ollamaGuideText = new TextBlock
                {
                    Text = "Run Ollama on Google Colab + ngrok (or local Ollama), paste the HTTPS ngrok URL (/v1 added automatically if omitted) and access token below, then click Fetch Models or Test Connection.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.82
                };
                var openColabButton = new Button { Content = "Open Colab + ngrok Notebook" };
                var useLocalhostButton = new Button { Content = "Use Localhost (:11434)" };
                var ollamaUrlBox = new TextBox
                {
                    Header = "Ollama / ngrok Base URL",
                    Text = _aiSettings.OllamaBaseUrl,
                    PlaceholderText = "https://xxxx.ngrok-free.app/v1  or  http://localhost:11434/v1"
                };
                useLocalhostButton.Click += (_, _) => ollamaUrlBox.Text = AiProviderSettings.DefaultOllamaBaseUrl;
                openColabButton.Click += async (_, _) =>
                {
                    await Launcher.LaunchUriAsync(new Uri(
                        "https://colab.research.google.com/github/alfredjoejr/AIIDE/blob/main/docs/AIIDE-Colab-Ollama.ipynb"));
                };

                var ollamaModelBox = new TextBox
                {
                    Header = "Ollama model name",
                    Text = _aiSettings.OllamaModel,
                    PlaceholderText = "qwen2.5-coder:7b"
                };
                var fetchModelsButton = new Button { Content = "Fetch Models" };
                var fetchedModelsCombo = new ComboBox
                {
                    Header = "Available models from server",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Visibility = Visibility.Collapsed
                };
                fetchedModelsCombo.SelectionChanged += (_, _) =>
                {
                    if (fetchedModelsCombo.SelectedItem is string picked && !string.IsNullOrWhiteSpace(picked))
                    {
                        ollamaModelBox.Text = picked;
                    }
                };

                var ollamaPresetGrid = new Grid
                {
                    ColumnSpacing = 6,
                    RowSpacing = 6,
                    ColumnDefinitions =
                    {
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                    },
                    RowDefinitions =
                    {
                        new RowDefinition { Height = GridLength.Auto },
                        new RowDefinition { Height = GridLength.Auto }
                    }
                };
                var ollamaPresets = new (string Label, string ModelId, int Row, int Col)[]
                {
                    ("qwen3-coder:30b", "qwen3-coder:30b", 0, 0),
                    ("qwen3-coder-next", "qwen3-coder-next", 0, 1),
                    ("devstral-small-2", "devstral-small-2", 1, 0),
                    ("gemma4:31b", "gemma4:31b", 1, 1)
                };
                foreach (var (label, modelId, row, col) in ollamaPresets)
                {
                    var btn = CreatePresetButton(label, modelId, ollamaModelBox);
                    Grid.SetRow(btn, row);
                    Grid.SetColumn(btn, col);
                    ollamaPresetGrid.Children.Add(btn);
                }

                var ollamaKeyBox = new PasswordBox
                {
                    Header = "Colab gateway Bearer token (leave blank for unprotected localhost Ollama)",
                    PlaceholderText = string.IsNullOrEmpty(_aiSettings.OllamaApiKey)
                        ? "Paste token printed by Colab notebook (optional)"
                        : "Leave blank to keep the saved Ollama token"
                };
                var ollamaSavedKeyLabel = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = string.IsNullOrEmpty(_aiSettings.OllamaApiKey)
                        ? "No Ollama/Colab token saved (optional for localhost)."
                        : $"Saved globally for Ollama ({MaskApiKey(_aiSettings.OllamaApiKey)}).",
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        string.IsNullOrEmpty(_aiSettings.OllamaApiKey)
                            ? Windows.UI.Color.FromArgb(255, 160, 160, 160)
                            : Windows.UI.Color.FromArgb(255, 78, 201, 176))
                };
                var clearOllamaKeyBox = new CheckBox { Content = "Remove the saved Ollama/Colab token" };

                var ollamaPanel = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        ollamaGuideText,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { openColabButton, useLocalhostButton }
                        },
                        ollamaUrlBox,
                        ollamaModelBox,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { fetchModelsButton }
                        },
                        fetchedModelsCombo,
                        ollamaPresetGrid,
                        ollamaKeyBox,
                        ollamaSavedKeyLabel,
                        clearOllamaKeyBox
                    }
                };

                void SyncProviderVisibility()
                {
                    var isOllama = providerCombo.SelectedIndex == 1;
                    nvidiaPanel.Visibility = isOllama ? Visibility.Collapsed : Visibility.Visible;
                    ollamaPanel.Visibility = isOllama ? Visibility.Visible : Visibility.Collapsed;
                }
                SyncProviderVisibility();

                var editModeCombo = new ComboBox
                {
                    Header = "Agent edit mode (switch anytime in the chatbox)",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = new[]
                    {
                        "Review \u2014 Ask before applying file edits",
                        "Auto \u00B7 Turbo \u2014 Apply file edits automatically (no permission needed)"
                    },
                    SelectedIndex = _aiSettings.EditMode == AiEditMode.Auto ? 1 : 0
                };

                AiProviderSettings BuildCandidateSettings()
                {
                    var nvidiaKey = clearKeyBox.IsChecked == true
                        ? string.Empty
                        : string.IsNullOrWhiteSpace(apiKeyBox.Password)
                            ? _aiSettings.ApiKey
                            : apiKeyBox.Password.Trim();
                    var ollamaKey = clearOllamaKeyBox.IsChecked == true
                        ? string.Empty
                        : string.IsNullOrWhiteSpace(ollamaKeyBox.Password)
                            ? _aiSettings.OllamaApiKey
                            : ollamaKeyBox.Password.Trim();

                    return _aiSettings with
                    {
                        ProviderKind = providerCombo.SelectedIndex == 1 ? AiProviderKind.Ollama : AiProviderKind.Nvidia,
                        BaseUrl = baseUrlBox.Text.Trim(),
                        Model = modelBox.Text.Trim(),
                        EmbeddingModel = embeddingModelBox.Text.Trim(),
                        ApiKey = nvidiaKey,
                        OllamaBaseUrl = string.IsNullOrWhiteSpace(ollamaUrlBox.Text)
                            ? AiProviderSettings.DefaultOllamaBaseUrl
                            : ollamaUrlBox.Text.Trim(),
                        OllamaModel = string.IsNullOrWhiteSpace(ollamaModelBox.Text)
                            ? AiProviderSettings.DefaultOllamaModel
                            : ollamaModelBox.Text.Trim(),
                        OllamaApiKey = ollamaKey,
                        EditMode = editModeCombo.SelectedIndex == 1 ? AiEditMode.Auto : AiEditMode.Review
                    };
                }

                var testConnectionButton = new Button { Content = "Test Connection" };
                var testStatusLabel = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Windows.UI.Color.FromArgb(255, 160, 160, 160))
                };

                fetchModelsButton.Click += async (_, _) =>
                {
                    fetchModelsButton.IsEnabled = false;
                    testStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Windows.UI.Color.FromArgb(255, 156, 220, 254));
                    testStatusLabel.Text = "Fetching models from Ollama / ngrok...";
                    try
                    {
                        var candidate = BuildCandidateSettings() with { ProviderKind = AiProviderKind.Ollama };
                        var models = await _nvidiaClient.ListModelsAsync(candidate, CancellationToken.None);
                        if (models.Count == 0)
                        {
                            testStatusLabel.Text = "Connected, but no pulled models were returned. Run '!ollama pull qwen2.5-coder:7b' first.";
                        }
                        else
                        {
                            fetchedModelsCombo.ItemsSource = models;
                            fetchedModelsCombo.Visibility = Visibility.Visible;
                            var currentIdx = models.ToList().FindIndex(m =>
                                string.Equals(m, ollamaModelBox.Text.Trim(), StringComparison.OrdinalIgnoreCase));
                            fetchedModelsCombo.SelectedIndex = currentIdx >= 0 ? currentIdx : 0;
                            testStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                                Windows.UI.Color.FromArgb(255, 78, 201, 176));
                            testStatusLabel.Text = $"Loaded {models.Count} model(s): {string.Join(", ", models.Take(5))}" +
                                                   (models.Count > 5 ? "..." : string.Empty);
                        }
                    }
                    catch (Exception ex)
                    {
                        testStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            Windows.UI.Color.FromArgb(255, 244, 135, 113));
                        testStatusLabel.Text = $"Could not fetch models: {ex.Message}";
                    }
                    finally
                    {
                        fetchModelsButton.IsEnabled = true;
                    }
                };

                testConnectionButton.Click += async (_, _) =>
                {
                    var candidateSettings = BuildCandidateSettings();

                    testConnectionButton.IsEnabled = false;
                    testStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Windows.UI.Color.FromArgb(255, 156, 220, 254));
                    testStatusLabel.Text = "Testing endpoint...";
                    using var timerCts = new CancellationTokenSource();
                    var startedAt = Environment.TickCount64;
                    async Task RunElapsedTickerAsync(CancellationToken token)
                    {
                        try
                        {
                            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                            while (await timer.WaitForNextTickAsync(token))
                            {
                                if (token.IsCancellationRequested)
                                {
                                    break;
                                }
                                var elapsedSec = Math.Max(1, (int)((Environment.TickCount64 - startedAt) / 1000));
                                testStatusLabel.Text = elapsedSec <= 3
                                    ? $"Testing endpoint ({elapsedSec}s)..."
                                    : $"Testing endpoint ({elapsedSec}s \u2014 loading model into GPU VRAM if cold)...";
                            }
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }
                    _ = RunElapsedTickerAsync(timerCts.Token);
                    try
                    {
                        var (reply, elapsedMs) = await _nvidiaClient.TestConnectionAsync(
                            candidateSettings,
                            CancellationToken.None);
                        timerCts.Cancel();
                        await _aiSettingsStore.SaveAsync(
                            candidateSettings,
                            clearApiKey: clearKeyBox.IsChecked == true,
                            clearOllamaApiKey: clearOllamaKeyBox.IsChecked == true);
                        _aiSettings = candidateSettings;
                        if (!string.IsNullOrEmpty(_aiSettings.ApiKey))
                        {
                            savedKeyLabel.Text = $"Saved globally for all folders ({MaskApiKey(_aiSettings.ApiKey)}). Leave blank above to keep it.";
                            savedKeyLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                                Windows.UI.Color.FromArgb(255, 78, 201, 176));
                        }
                        if (!string.IsNullOrEmpty(_aiSettings.OllamaApiKey))
                        {
                            ollamaSavedKeyLabel.Text = $"Saved globally for Ollama ({MaskApiKey(_aiSettings.OllamaApiKey)}).";
                            ollamaSavedKeyLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                                Windows.UI.Color.FromArgb(255, 78, 201, 176));
                        }
                        UpdateEditModeUi();
                        UpdateModelStatusText();
                        UpdateAiEmptyState();

                        testStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            Windows.UI.Color.FromArgb(255, 78, 201, 176));
                        var preview = reply.Length > 120 ? reply[..120] + "..." : reply;
                        testStatusLabel.Text = $"Connected ({elapsedMs} ms) & saved globally: {preview}";
                    }
                    catch (Exception ex)
                    {
                        timerCts.Cancel();
                        testStatusLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            Windows.UI.Color.FromArgb(255, 244, 135, 113));
                        testStatusLabel.Text = $"Connection failed: {ex.Message}";
                    }
                    finally
                    {
                        timerCts.Cancel();
                        testConnectionButton.IsEnabled = true;
                    }
                };

                var supabaseUrlBox = new TextBox
                {
                    Header = "Supabase Project URL",
                    Text = _aiSettings.SupabaseUrl,
                    PlaceholderText = AiProviderSettings.DefaultSupabaseUrl
                };
                var supabaseKeyBox = new TextBox
                {
                    Header = "Supabase Publishable Key",
                    Text = _aiSettings.SupabasePublishableKey,
                    PlaceholderText = "sb_publishable_..."
                };
                var supabaseEmailBox = new TextBox
                {
                    Header = "Supabase Account Email",
                    Text = _aiSettings.SupabaseUserEmail,
                    PlaceholderText = "you@example.com"
                };
                var supabasePasswordBox = new PasswordBox
                {
                    Header = "Supabase Password",
                    PlaceholderText = "Enter password to sign in or sign up"
                };
                var supabaseStatusLabel = new TextBlock
                {
                    Text = _aiSettings.HasSupabaseSession
                        ? $"Signed in to Supabase as {(_aiSettings.SupabaseUserEmail.Length > 0 ? _aiSettings.SupabaseUserEmail : "authenticated user")}."
                        : "Not signed in to Supabase (local SQLite memory remains active).",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Windows.UI.Color.FromArgb(255, 156, 220, 254))
                };
                var signInButton = new Button { Content = "Sign In" };
                var signUpButton = new Button { Content = "Sign Up" };
                var signOutButton = new Button
                {
                    Content = "Sign Out",
                    IsEnabled = _aiSettings.HasSupabaseSession
                };

                var settingsError = new TextBlock
                {
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Windows.UI.Color.FromArgb(255, 244, 135, 113)),
                    TextWrapping = TextWrapping.Wrap
                };
                var privacyNote = new TextBlock
                {
                    Text = "All 4 memory layers live locally in SQLite (%LOCALAPPDATA%\\AIIDE\\ai-memory.db). When signed in, Layers 3 & 4 sync to Supabase Postgres with pgvector + RLS. API keys and Supabase tokens are encrypted with Windows DPAPI.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Windows.UI.Color.FromArgb(255, 190, 190, 190))
                };

                void SetAuthControlsEnabled(bool enabled)
                {
                    signInButton.IsEnabled = enabled;
                    signUpButton.IsEnabled = enabled;
                    signOutButton.IsEnabled = enabled && _aiSettings.HasSupabaseSession;
                }

                signInButton.Click += async (_, _) =>
                {
                    var url = supabaseUrlBox.Text.Trim();
                    var pubKey = supabaseKeyBox.Text.Trim();
                    var email = supabaseEmailBox.Text.Trim();
                    var password = supabasePasswordBox.Password;
                    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
                    {
                        supabaseStatusLabel.Text = "Enter your Supabase email and password first.";
                        return;
                    }

                    SetAuthControlsEnabled(false);
                    supabaseStatusLabel.Text = "Signing in to Supabase...";
                    try
                    {
                        var session = await _supabaseClient.SignInWithPasswordAsync(url, pubKey, email, password);
                        await _aiSettingsStore.SaveSupabaseSessionAsync(
                            session.AccessToken,
                            session.RefreshToken,
                            session.UserEmail);
                        _aiSettings = _aiSettings with
                        {
                            SupabaseUrl = url,
                            SupabasePublishableKey = pubKey,
                            SupabaseUserEmail = session.UserEmail,
                            SupabaseAccessToken = session.AccessToken,
                            SupabaseRefreshToken = session.RefreshToken
                        };
                        supabasePasswordBox.Password = string.Empty;
                        supabaseStatusLabel.Text = $"Signed in as {session.UserEmail}.";
                        UpdateModelStatusText();
                        if (!string.IsNullOrWhiteSpace(_workspacePath))
                        {
                            _ = SyncWorkspaceSilentlyAsync(_workspacePath);
                        }
                    }
                    catch (Exception ex)
                    {
                        supabaseStatusLabel.Text = ex.Message;
                    }
                    finally
                    {
                        SetAuthControlsEnabled(true);
                    }
                };

                signUpButton.Click += async (_, _) =>
                {
                    var url = supabaseUrlBox.Text.Trim();
                    var pubKey = supabaseKeyBox.Text.Trim();
                    var email = supabaseEmailBox.Text.Trim();
                    var password = supabasePasswordBox.Password;
                    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
                    {
                        supabaseStatusLabel.Text = "Enter an email and password to create a Supabase account.";
                        return;
                    }

                    SetAuthControlsEnabled(false);
                    supabaseStatusLabel.Text = "Creating Supabase account...";
                    try
                    {
                        var result = await _supabaseClient.SignUpAsync(url, pubKey, email, password);
                        if (result.Session is { } session)
                        {
                            await _aiSettingsStore.SaveSupabaseSessionAsync(
                                session.AccessToken,
                                session.RefreshToken,
                                session.UserEmail);
                            _aiSettings = _aiSettings with
                            {
                                SupabaseUrl = url,
                                SupabasePublishableKey = pubKey,
                                SupabaseUserEmail = session.UserEmail,
                                SupabaseAccessToken = session.AccessToken,
                                SupabaseRefreshToken = session.RefreshToken
                            };
                            supabasePasswordBox.Password = string.Empty;
                            UpdateModelStatusText();
                        }
                        supabaseStatusLabel.Text = result.Message;
                    }
                    catch (Exception ex)
                    {
                        supabaseStatusLabel.Text = ex.Message;
                    }
                    finally
                    {
                        SetAuthControlsEnabled(true);
                    }
                };

                signOutButton.Click += async (_, _) =>
                {
                    await _aiSettingsStore.ClearSupabaseSessionAsync();
                    _aiSettings = _aiSettings with
                    {
                        SupabaseAccessToken = string.Empty,
                        SupabaseRefreshToken = string.Empty
                    };
                    supabaseStatusLabel.Text = "Signed out of Supabase. Local SQLite memory remains active.";
                    signOutButton.IsEnabled = false;
                    UpdateModelStatusText();
                };

                var contentPanel = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        providerCombo,
                        nvidiaPanel,
                        ollamaPanel,
                        editModeCombo,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { testConnectionButton }
                        },
                        testStatusLabel,
                        new Border { Height = 1, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 60, 60, 60)), Margin = new Thickness(0, 4, 0, 4) },
                        new TextBlock { Text = "Supabase Cloud Memory Sync (pgvector + RLS)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                        supabaseUrlBox,
                        supabaseKeyBox,
                        supabaseEmailBox,
                        supabasePasswordBox,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { signInButton, signUpButton, signOutButton }
                        },
                        supabaseStatusLabel,
                        settingsError,
                        privacyNote
                    }
                };

                var dialog = new ContentDialog
                {
                    Title = "AI Provider & Memory Settings",
                    PrimaryButtonText = "Save",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = RootGrid.XamlRoot,
                    Content = new ScrollViewer
                    {
                        MaxHeight = 520,
                        HorizontalScrollMode = ScrollMode.Disabled,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Padding = new Thickness(0, 0, 14, 0),
                        Content = contentPanel
                    }
                };

                void UpdateValidity()
                {
                    var isOllama = providerCombo.SelectedIndex == 1;
                    var activeUrl = isOllama ? ollamaUrlBox.Text : baseUrlBox.Text;
                    var activeModel = isOllama ? ollamaModelBox.Text : modelBox.Text;
                    var endpointError = ValidateApiBaseUrl(activeUrl);
                    var sbUrlError = string.IsNullOrWhiteSpace(supabaseUrlBox.Text)
                        ? null
                        : ValidateHttpsOnlyUrl(supabaseUrlBox.Text);
                    settingsError.Text = endpointError
                        ?? sbUrlError
                        ?? (string.IsNullOrWhiteSpace(activeModel) ? "Enter a model name." : string.Empty);
                    dialog.IsPrimaryButtonEnabled = settingsError.Text.Length == 0;
                }

                providerCombo.SelectionChanged += (_, _) =>
                {
                    SyncProviderVisibility();
                    UpdateValidity();
                };
                baseUrlBox.TextChanged += (_, _) => UpdateValidity();
                modelBox.TextChanged += (_, _) => UpdateValidity();
                ollamaUrlBox.TextChanged += (_, _) => UpdateValidity();
                ollamaModelBox.TextChanged += (_, _) => UpdateValidity();
                supabaseUrlBox.TextChanged += (_, _) => UpdateValidity();
                UpdateValidity();

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                var clearNvidiaKey = clearKeyBox.IsChecked == true;
                var clearOllamaKey = clearOllamaKeyBox.IsChecked == true;
                var updatedSettings = BuildCandidateSettings() with
                {
                    SupabaseUrl = string.IsNullOrWhiteSpace(supabaseUrlBox.Text)
                        ? AiProviderSettings.DefaultSupabaseUrl
                        : supabaseUrlBox.Text.Trim(),
                    SupabasePublishableKey = string.IsNullOrWhiteSpace(supabaseKeyBox.Text)
                        ? AiProviderSettings.DefaultSupabasePublishableKey
                        : supabaseKeyBox.Text.Trim(),
                    SupabaseUserEmail = supabaseEmailBox.Text.Trim()
                };
                try
                {
                    await _aiSettingsStore.SaveAsync(updatedSettings, clearNvidiaKey, clearOllamaKey);
                    _aiSettings = updatedSettings;
                    UpdateEditModeUi();
                    UpdateModelStatusText();
                    UpdateAiEmptyState();
                    SetStatus("AI provider and memory settings saved.");
                }
                catch (Exception exception)
                {
                    SetStatus($"AI settings could not be saved: {exception.Message}");
                }
            }

            private static string? ValidateApiBaseUrl(string value)
            {
                if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
                {
                    return "Enter a valid API base URL.";
                }
                if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
                {
                    return "Use an API base URL without a query string or fragment.";
                }
                if (uri.Scheme == Uri.UriSchemeHttps)
                {
                    return null;
                }
                if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
                {
                    return null;
                }
                return "Use HTTPS for remote endpoints; HTTP is allowed only for a local service.";
            }

            private static string? ValidateHttpsOnlyUrl(string value)
            {
                if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                {
                    return "Supabase Project URL must use HTTPS.";
                }
                return null;
            }

            private async void ProjectMemoryButton_Click(object sender, RoutedEventArgs e)
            {
                if (string.IsNullOrWhiteSpace(_workspacePath) || string.IsNullOrWhiteSpace(_conversationId))
                {
                    SetStatus("Open a workspace before opening Memory.");
                    return;
                }

                await _aiInitialization;
                if (!_aiStorageReady)
                {
                    SetStatus("AI memory storage is unavailable.");
                    return;
                }

                var workspacePath = _workspacePath;
                var conversationId = _conversationId;
                var (workspaceKey, workspaceName) = WorkspaceIdentity.Compute(workspacePath);
                var openAgentsAfterClose = false;

                var statusBanner = new TextBlock
                {
                    Text = _aiSettings.HasSupabaseSession
                        ? $"Workspace: {workspaceName} ({workspaceKey}) \u00B7 Cloud sync connected"
                        : $"Workspace: {workspaceName} ({workspaceKey}) \u00B7 Local SQLite",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 11,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Windows.UI.Color.FromArgb(255, 156, 220, 254))
                };

                // Layer switcher buttons
                var tabWorkingBtn = new Button { Content = "1. Working" };
                var tabRulesBtn = new Button { Content = "2. Rules" };
                var tabSemanticBtn = new Button { Content = "3. Semantic" };
                var tabEpisodicBtn = new Button { Content = "4. Episodic" };

                // Layer 1: Working Memory panel
                var workingStatsText = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var workingSummaryBox = new TextBox
                {
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    MinHeight = 150,
                    MaxHeight = 220
                };
                var compactNowBtn = new Button { Content = "Compact Now" };
                var clearChatBtn = new Button { Content = "Clear Session Chat" };
                var workingPanel = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = "Layer 1 \u00B7 Working Memory (single-session context, open tabs, terminal, rolling summary)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                        workingStatsText,
                        new TextBlock { Text = "Rolling compaction summary:" },
                        workingSummaryBox,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { compactNowBtn, clearChatBtn }
                        }
                    }
                };

                // Layer 2: Project Rules panel
                var detectedRulesText = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var openAgentsBtn = new Button { Content = "Create / Open AGENTS.md" };
                var memoryBox = new TextBox
                {
                    Header = "SQLite Project Notes (injected alongside repo AGENTS.md / .rules)",
                    Text = _projectMemory,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    MinHeight = 160,
                    MaxLength = 12000,
                    PlaceholderText = "Project conventions, architecture notes, or decisions to retain..."
                };
                var rulesPanel = new StackPanel
                {
                    Spacing = 8,
                    Visibility = Visibility.Collapsed,
                    Children =
                    {
                        new TextBlock { Text = "Layer 2 \u00B7 Project Rules (permanent per repo)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                        detectedRulesText,
                        openAgentsBtn,
                        memoryBox
                    }
                };

                // Layer 3: Semantic Memory panel
                var semCategoryBox = new ComboBox
                {
                    Header = "Category",
                    ItemsSource = new[] { "fact", "preference", "architecture", "convention" },
                    SelectedIndex = 0,
                    MinWidth = 140
                };
                var semScopeBox = new ComboBox
                {
                    Header = "Scope",
                    ItemsSource = new[] { "workspace", "global" },
                    SelectedIndex = 0,
                    MinWidth = 130
                };
                var semTitleBox = new TextBox { Header = "Title", PlaceholderText = "Short memory title..." };
                var semContentBox = new TextBox
                {
                    Header = "Content",
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    MinHeight = 60,
                    PlaceholderText = "Durable fact, preference, or architectural decision..."
                };
                var semAddBtn = new Button { Content = "Add Memory" };
                var semSyncBtn = new Button
                {
                    Content = "Sync Supabase Now",
                    IsEnabled = _aiSettings.HasSupabaseSession
                };
                var semListPanel = new StackPanel { Spacing = 6 };
                var semanticPanel = new StackPanel
                {
                    Spacing = 8,
                    Visibility = Visibility.Collapsed,
                    Children =
                    {
                        new TextBlock { Text = "Layer 3 \u00B7 Semantic Memory (cross-session hybrid search)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { semCategoryBox, semScopeBox }
                        },
                        semTitleBox,
                        semContentBox,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Children = { semAddBtn, semSyncBtn }
                        },
                        new TextBlock { Text = "Stored semantic memories:" },
                        semListPanel
                    }
                };

                // Layer 4: Episodic & Checkpoints panel
                var checkpointText = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var completeCheckpointBtn = new Button { Content = "Mark Checkpoint Completed", Visibility = Visibility.Collapsed };
                var episodicListPanel = new StackPanel { Spacing = 6 };
                var episodicPanel = new StackPanel
                {
                    Spacing = 8,
                    Visibility = Visibility.Collapsed,
                    Children =
                    {
                        new TextBlock { Text = "Layer 4 \u00B7 Episodic Traces & Task Checkpoints", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                        new Border
                        {
                            BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 65, 65, 65)),
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(8),
                            Child = new StackPanel
                            {
                                Spacing = 6,
                                Children = { checkpointText, completeCheckpointBtn }
                            }
                        },
                        new TextBlock { Text = "Recent episodic traces:" },
                        episodicListPanel
                    }
                };

                TaskCheckpointEntry? activeCheckpoint = null;

                async Task RefreshWorkingAsync()
                {
                    var count = await _aiMemoryStore.GetMessageCountAsync(conversationId);
                    var usage = await _aiMemoryStore.GetUsageAsync(conversationId);
                    var summary = await _aiMemoryStore.GetConversationSummaryAsync(conversationId);
                    var activeTab = TabList.SelectedItem as EditorTab;
                    workingStatsText.Text = $"Messages: {count} \u00B7 Tokens: in {usage.Prompt:N0} / out {usage.Completion:N0} \u00B7 Open tabs: {_tabs.Count}" +
                                            (activeTab is not null ? $" (active: {activeTab.Name})" : string.Empty);
                    workingSummaryBox.Text = summary is null || string.IsNullOrWhiteSpace(summary.Summary)
                        ? "(No compaction summary yet. Older turns compact automatically once history grows past 32 messages or 120 KB.)"
                        : summary.Summary;
                }

                async Task RefreshRulesAsync()
                {
                    var rules = await ProjectRulesLoader.LoadAsync(workspacePath);
                    detectedRulesText.Text = rules.Count == 0
                        ? "Detected repo rule files: none (click below to create AGENTS.md)."
                        : "Detected repo rule files: " + string.Join(", ", rules.Select(r => $"{r.RelativePath} ({r.Content.Length:N0} chars)"));
                }

                async Task RefreshSemanticAsync()
                {
                    semListPanel.Children.Clear();
                    var items = await _aiMemoryStore.ListSemanticMemoriesAsync(workspaceKey, 50);
                    if (items.Count == 0)
                    {
                        semListPanel.Children.Add(new TextBlock { Text = "(No semantic memories saved yet.)", Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 160, 160, 160)) });
                        return;
                    }

                    foreach (var item in items)
                    {
                        var scopeLabel = item.WorkspaceKey == "global" ? "global" : "workspace";
                        var syncLabel = item.DirtySync ? "local/pending sync" : "synced";
                        var modelLabel = string.IsNullOrWhiteSpace(item.SourceModel) ? "" : $" \u00B7 {item.SourceModel}";
                        var deleteBtn = new Button { Content = "Delete" };
                        var capturedId = item.ClientId;
                        deleteBtn.Click += async (_, _) =>
                        {
                            deleteBtn.IsEnabled = false;
                            try
                            {
                                await _aiMemoryStore.DeleteSemanticMemoryAsync(capturedId);
                                if (_aiSettings.HasSupabaseSession)
                                {
                                    await _supabaseClient.DeleteSemanticMemoryAsync(
                                        _aiSettings,
                                        capturedId,
                                        OnSupabaseSessionRefreshedAsync);
                                }
                                statusBanner.Text = "Semantic memory deleted.";
                                await RefreshSemanticAsync();
                            }
                            catch (Exception ex)
                            {
                                statusBanner.Text = $"Delete warning: {ex.Message}";
                                await RefreshSemanticAsync();
                            }
                        };

                        semListPanel.Children.Add(new Border
                        {
                            BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 60, 60, 60)),
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(8),
                            Child = new StackPanel
                            {
                                Spacing = 4,
                                Children =
                                {
                                    new TextBlock
                                    {
                                        Text = $"[{item.Category} \u00B7 {scopeLabel}{modelLabel} \u00B7 {syncLabel}] {item.Title}",
                                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                                        TextWrapping = TextWrapping.Wrap
                                    },
                                    new TextBlock { Text = item.Content, TextWrapping = TextWrapping.Wrap },
                                    deleteBtn
                                }
                            }
                        });
                    }
                }

                async Task RefreshEpisodicAsync()
                {
                    activeCheckpoint = await _aiMemoryStore.GetActiveCheckpointAsync(workspaceKey);
                    if (activeCheckpoint is null)
                    {
                        checkpointText.Text = "Active checkpoint: none.";
                        completeCheckpointBtn.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        checkpointText.Text =
                            $"Active checkpoint: {activeCheckpoint.TaskTitle} ({activeCheckpoint.Status})\n" +
                            $"Completed ({activeCheckpoint.CompletedSteps.Count}): {string.Join("; ", activeCheckpoint.CompletedSteps)}\n" +
                            $"Remaining ({activeCheckpoint.RemainingSteps.Count}): {string.Join("; ", activeCheckpoint.RemainingSteps)}" +
                            (string.IsNullOrWhiteSpace(activeCheckpoint.Notes) ? "" : $"\nNotes: {activeCheckpoint.Notes}");
                        completeCheckpointBtn.Visibility = Visibility.Visible;
                    }

                    episodicListPanel.Children.Clear();
                    var traces = await _aiMemoryStore.ListEpisodicMemoriesAsync(workspaceKey, 25);
                    if (traces.Count == 0)
                    {
                        episodicListPanel.Children.Add(new TextBlock { Text = "(No episodic traces recorded yet.)", Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 160, 160, 160)) });
                        return;
                    }

                    foreach (var trace in traces)
                    {
                        var details = $"[{trace.EventType} @ {trace.CreatedUtc:yyyy-MM-dd HH:mm}Z" +
                                      (string.IsNullOrWhiteSpace(trace.SourceModel) ? "" : $" \u00B7 {trace.SourceModel}") +
                                      $"] {trace.Summary}";
                        if (!string.IsNullOrWhiteSpace(trace.WhatFailed))
                        {
                            details += $"\nFailed: {trace.WhatFailed}";
                        }
                        if (!string.IsNullOrWhiteSpace(trace.WhatFixedIt))
                        {
                            details += $"\nFixed: {trace.WhatFixedIt}";
                        }
                        episodicListPanel.Children.Add(new Border
                        {
                            BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 60, 60, 60)),
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(8),
                            Child = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap }
                        });
                    }
                }

                void ShowLayer(int layerIndex)
                {
                    workingPanel.Visibility = layerIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
                    rulesPanel.Visibility = layerIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
                    semanticPanel.Visibility = layerIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
                    episodicPanel.Visibility = layerIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
                }

                tabWorkingBtn.Click += (_, _) => ShowLayer(0);
                tabRulesBtn.Click += (_, _) => ShowLayer(1);
                tabSemanticBtn.Click += (_, _) => ShowLayer(2);
                tabEpisodicBtn.Click += (_, _) => ShowLayer(3);

                compactNowBtn.Click += async (_, _) =>
                {
                    compactNowBtn.IsEnabled = false;
                    statusBanner.Text = "Compacting working memory...";
                    try
                    {
                        await _aiAgent.CompactNowAsync(_aiSettings, workspacePath, conversationId, CancellationToken.None);
                        await RefreshWorkingAsync();
                        await RefreshEpisodicAsync();
                        statusBanner.Text = "Working memory compacted.";
                    }
                    catch (Exception ex)
                    {
                        statusBanner.Text = $"Compaction failed: {ex.Message}";
                    }
                    finally
                    {
                        compactNowBtn.IsEnabled = true;
                    }
                };

                clearChatBtn.Click += async (_, _) =>
                {
                    clearChatBtn.IsEnabled = false;
                    try
                    {
                        await _aiMemoryStore.ClearConversationMessagesAsync(conversationId);
                        _aiMessages.Clear();
                        await RefreshWorkingAsync();
                        await RefreshAiUsageAsync();
                        statusBanner.Text = "Session chat history cleared. Layers 2, 3, and 4 were preserved.";
                    }
                    finally
                    {
                        clearChatBtn.IsEnabled = true;
                    }
                };

                semAddBtn.Click += async (_, _) =>
                {
                    var title = semTitleBox.Text.Trim();
                    var content = semContentBox.Text.Trim();
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(content))
                    {
                        statusBanner.Text = "Enter both a title and content for the semantic memory.";
                        return;
                    }

                    semAddBtn.IsEnabled = false;
                    statusBanner.Text = "Saving semantic memory...";
                    try
                    {
                        var scope = semScopeBox.SelectedItem as string == "global" ? "global" : workspaceKey;
                        var scopeName = scope == "global" ? "Global" : workspaceName;
                        var category = semCategoryBox.SelectedItem as string ?? "fact";
                        var embedding = await _nvidiaClient.CreateEmbeddingAsync(
                            _aiSettings,
                            $"{title}\n{content}",
                            isQuery: false,
                            CancellationToken.None);
                        await _aiMemoryStore.UpsertSemanticMemoryAsync(new SemanticMemoryEntry(
                            WorkspaceIdentity.NewClientId(),
                            scope,
                            scopeName,
                            category,
                            title,
                            content,
                            [],
                            _aiSettings.EffectiveModel,
                            embedding is not null ? _aiSettings.EmbeddingModel.Trim() : null,
                            embedding,
                            DateTimeOffset.UtcNow,
                            DirtySync: true));
                        semTitleBox.Text = string.Empty;
                        semContentBox.Text = string.Empty;
                        await RefreshSemanticAsync();
                        statusBanner.Text = "Saved semantic memory locally" + (embedding is not null ? " with vector embedding." : ".");
                    }
                    catch (Exception ex)
                    {
                        statusBanner.Text = $"Could not save semantic memory: {ex.Message}";
                    }
                    finally
                    {
                        semAddBtn.IsEnabled = true;
                    }
                };

                semSyncBtn.Click += async (_, _) =>
                {
                    semSyncBtn.IsEnabled = false;
                    statusBanner.Text = "Syncing with Supabase...";
                    try
                    {
                        var sync = await _supabaseClient.SyncWorkspaceAsync(
                            _aiSettings,
                            _aiMemoryStore,
                            workspaceKey,
                            OnSupabaseSessionRefreshedAsync);
                        await RefreshSemanticAsync();
                        await RefreshEpisodicAsync();
                        statusBanner.Text =
                            $"Supabase sync complete \u00B7 pushed ({sync.PushedSemantic} sem, {sync.PushedEpisodic} ep, {sync.PushedCheckpoints} cp) \u00B7 pulled ({sync.PulledSemantic} sem, {sync.PulledEpisodic} ep, {sync.PulledCheckpoints} cp).";
                        UpdateModelStatusText("SQLite + Supabase");
                    }
                    catch (Exception ex)
                    {
                        statusBanner.Text = $"Supabase sync failed: {ex.Message}";
                    }
                    finally
                    {
                        semSyncBtn.IsEnabled = _aiSettings.HasSupabaseSession;
                    }
                };

                completeCheckpointBtn.Click += async (_, _) =>
                {
                    if (activeCheckpoint is null)
                    {
                        return;
                    }
                    var updated = activeCheckpoint with
                    {
                        Status = "completed",
                        UpdatedUtc = DateTimeOffset.UtcNow,
                        DirtySync = true
                    };
                    await _aiMemoryStore.UpsertTaskCheckpointAsync(updated);
                    await RefreshEpisodicAsync();
                    await RefreshAiUsageAsync();
                    statusBanner.Text = $"Marked checkpoint '{updated.TaskTitle}' as completed.";
                };

                await RefreshWorkingAsync();
                await RefreshRulesAsync();
                await RefreshSemanticAsync();
                await RefreshEpisodicAsync();

                var dialog = new ContentDialog
                {
                    Title = "4-Layer Model-Agnostic Memory",
                    PrimaryButtonText = "Save Project Notes",
                    CloseButtonText = "Close",
                    DefaultButton = ContentDialogButton.Close,
                    MaxWidth = 680,
                    XamlRoot = RootGrid.XamlRoot,
                    Content = new StackPanel
                    {
                        Spacing = 10,
                        MinWidth = 460,
                        Children =
                        {
                            new StackPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Spacing = 6,
                                Children = { tabWorkingBtn, tabRulesBtn, tabSemanticBtn, tabEpisodicBtn }
                            },
                            new ScrollViewer
                            {
                                MaxHeight = 430,
                                HorizontalScrollMode = ScrollMode.Disabled,
                                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                                Padding = new Thickness(0, 0, 14, 0),
                                Content = new StackPanel
                                {
                                    Children = { workingPanel, rulesPanel, semanticPanel, episodicPanel }
                                }
                            },
                            statusBanner
                        }
                    }
                };

                openAgentsBtn.Click += (_, _) =>
                {
                    openAgentsAfterClose = true;
                    dialog.Hide();
                };

                var dialogResult = await dialog.ShowAsync();
                if (dialogResult == ContentDialogResult.Primary || openAgentsAfterClose)
                {
                    try
                    {
                        if (!string.Equals(_projectMemory, memoryBox.Text, StringComparison.Ordinal))
                        {
                            await _aiMemoryStore.SaveProjectMemoryAsync(workspacePath, memoryBox.Text);
                            _projectMemory = memoryBox.Text;
                            SetStatus("Project memory notes saved.");
                        }
                    }
                    catch (Exception exception)
                    {
                        SetStatus($"Project memory could not be saved: {exception.Message}");
                    }
                }

                if (openAgentsAfterClose)
                {
                    await CreateOrOpenAgentsMdAsync(workspacePath);
                }
            }

            private async Task CreateOrOpenAgentsMdAsync(string workspacePath)
            {
                var agentsPath = Path.Combine(workspacePath, "AGENTS.md");
                if (!File.Exists(agentsPath))
                {
                    var template = """
                        # Project Rules (AGENTS.md)

                        ## Tech Stack & Architecture
                        - Describe your languages, frameworks, and key entry points here.

                        ## Coding Conventions
                        - Describe formatting, naming, and testing expectations here.
                        """;
                    await File.WriteAllTextAsync(agentsPath, template);
                    _aiAgent.InvalidateWorkspaceIndex();
                    RefreshWorkspaceTree();
                }
                await OpenFileAsync(agentsPath);
            }

            private async void AiModeMenuItem_Click(object sender, RoutedEventArgs e)
            {
                var tag = (sender as FrameworkElement)?.Tag as string;
                var targetMode = string.Equals(tag, "auto", StringComparison.OrdinalIgnoreCase)
                    ? AiEditMode.Auto
                    : AiEditMode.Review;
                await SetAgentEditModeAsync(targetMode);
            }

            private async Task SetAgentEditModeAsync(AiEditMode mode)
            {
                _aiSettings = _aiSettings with { EditMode = mode };
                UpdateEditModeUi();
                if (_aiStorageReady)
                {
                    await PersistPreferencesSilentlyAsync();
                }
                SetStatus(mode == AiEditMode.Auto
                    ? "Agent switched to Auto \u00B7 Turbo mode (edits apply directly without asking)."
                    : "Agent switched to Review mode (asks before applying edits).");
            }

            private void UpdateEditModeUi()
            {
                var isAuto = _aiSettings.EditMode == AiEditMode.Auto;
                AiModeReviewItem.IsChecked = !isAuto;
                AiModeAutoItem.IsChecked = isAuto;
                AiModeLabel.Text = isAuto ? "Auto \u00B7 Turbo" : "Review";
                AiModeIcon.Glyph = isAuto ? "\uE945" : "\uEA18";
                var accentColor = isAuto
                    ? Windows.UI.Color.FromArgb(255, 78, 201, 176)
                    : Windows.UI.Color.FromArgb(255, 156, 220, 254);
                AiModeIcon.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(accentColor);
                AiModeButton.BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    isAuto
                        ? Windows.UI.Color.FromArgb(255, 46, 125, 107)
                        : Windows.UI.Color.FromArgb(255, 60, 60, 60));
                UpdateAiEmptyState();
            }

            private void UpdateAiEmptyState()
            {
                AiEmptyStatePanel.Visibility = _aiMessages.Count == 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;

                var requiresNvidiaKey = Uri.TryCreate(_aiSettings.EffectiveBaseUrl, UriKind.Absolute, out var uri) &&
                                        uri.Host.Equals("integrate.api.nvidia.com", StringComparison.OrdinalIgnoreCase);
                var hasRequiredKey = !requiresNvidiaKey || !string.IsNullOrWhiteSpace(_aiSettings.EffectiveApiKey);
                AiConfigureKeyButton.Visibility = hasRequiredKey ? Visibility.Collapsed : Visibility.Visible;

                var modeNote = _aiSettings.EditMode == AiEditMode.Auto
                    ? "Auto \u00B7 Turbo mode active (edits apply immediately)."
                    : "Review mode active (confirm before applying edits).";
                AiEmptyStateSubtitle.Text = hasRequiredKey
                    ? $"Provider ready ({_aiSettings.EffectiveModel}). {modeNote} Press Enter to send (Shift+Enter for newline)."
                    : "Configure an API key or endpoint access token in Settings to connect your model.";
            }

            private async Task StartNewAgentChatAsync()
            {
                _aiTurnCts?.Cancel();
                if (_aiStorageReady && !string.IsNullOrWhiteSpace(_conversationId))
                {
                    await _aiMemoryStore.ClearConversationMessagesAsync(_conversationId);
                }
                _aiMessages.Clear();
                await RefreshAiUsageAsync();
                UpdateAiEmptyState();
                SetAgentVisible(true);
                AiPromptBox.Focus(FocusState.Programmatic);
                SetStatus("Started new agent chat.");
            }

            private async void AiAttachImageButton_Click(object sender, RoutedEventArgs e)
            {
                if (_aiBusy)
                {
                    return;
                }

                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".webp");
                picker.FileTypeFilter.Add(".gif");
                picker.FileTypeFilter.Add(".bmp");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

                var files = await picker.PickMultipleFilesAsync();
                if (files is null || files.Count == 0)
                {
                    return;
                }

                foreach (var file in files)
                {
                    if (_pendingImages.Count >= MaxPendingImages)
                    {
                        SetStatus($"You can attach up to {MaxPendingImages} images per message.");
                        break;
                    }
                    await AddStorageFileImageAsync(file);
                }
                await RefreshAttachmentsStripAsync();
            }

            private async Task AddStorageFileImageAsync(IStorageFile file)
            {
                var mime = GetImageMimeType(file.Name);
                if (mime is null)
                {
                    return;
                }

                try
                {
                    using var stream = await file.OpenReadAsync();
                    var length = stream.Size;
                    if (length == 0 || length > MaxImageBytes * 4)
                    {
                        SetStatus($"Image '{file.Name}' is too large.");
                        return;
                    }

                    byte[]? rawBytes = null;
                    if (length <= 250 * 1024)
                    {
                        rawBytes = new byte[length];
                        using var reader = new DataReader(stream);
                        await reader.LoadAsync((uint)length);
                        reader.ReadBytes(rawBytes);
                        stream.Seek(0);
                    }

                    var (finalName, finalMime, optimizedBytes) = await EncodeOptimizedImageAsync(
                        stream,
                        file.Name,
                        mime,
                        rawBytes);
                    if (optimizedBytes.Length > MaxImageBytes)
                    {
                        SetStatus($"Image '{file.Name}' stays above 5 MB even after compression.");
                        return;
                    }

                    var dataUrl = $"data:{finalMime};base64,{Convert.ToBase64String(optimizedBytes)}";
                    _pendingImages.Add(new AiImageAttachment(finalName, finalMime, dataUrl, optimizedBytes.Length));
                    SetStatus($"Attached {finalName} ({Math.Max(1, optimizedBytes.Length / 1024)} KB)");
                }
                catch (Exception ex)
                {
                    SetStatus($"Could not attach image: {ex.Message}");
                }
            }

            private static async Task<(string FileName, string MimeType, byte[] Bytes)> EncodeOptimizedImageAsync(
                IRandomAccessStream sourceStream,
                string originalName,
                string? originalMime,
                byte[]? rawBytesIfLoaded)
            {
                const uint maxDimension = 1440;
                const int directKeepMaxBytes = 250 * 1024;

                var decoder = await BitmapDecoder.CreateAsync(sourceStream);
                var width = decoder.PixelWidth;
                var height = decoder.PixelHeight;

                if (width <= maxDimension &&
                    height <= maxDimension &&
                    rawBytesIfLoaded is { Length: > 0 and <= directKeepMaxBytes } &&
                    originalMime is not null)
                {
                    return (originalName, originalMime, rawBytesIfLoaded);
                }

                var targetWidth = width;
                var targetHeight = height;
                var longest = Math.Max(width, height);
                if (longest > maxDimension && longest > 0)
                {
                    var scale = (double)maxDimension / longest;
                    targetWidth = Math.Max(1u, (uint)Math.Round(width * scale));
                    targetHeight = Math.Max(1u, (uint)Math.Round(height * scale));
                }

                var transform = new BitmapTransform
                {
                    ScaledWidth = targetWidth,
                    ScaledHeight = targetHeight,
                    InterpolationMode = BitmapInterpolationMode.Fant
                };

                using var decoded = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                using var jpegStream = new InMemoryRandomAccessStream();
                var qualityProps = new BitmapPropertySet
                {
                    {
                        "ImageQuality",
                        new BitmapTypedValue(0.85f, Windows.Foundation.PropertyType.Single)
                    }
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, jpegStream, qualityProps);
                encoder.SetSoftwareBitmap(decoded);
                await encoder.FlushAsync();

                jpegStream.Seek(0);
                var resultBytes = new byte[jpegStream.Size];
                using (var reader = new DataReader(jpegStream))
                {
                    await reader.LoadAsync((uint)jpegStream.Size);
                    reader.ReadBytes(resultBytes);
                }

                var baseName = Path.GetFileNameWithoutExtension(originalName);
                var jpegName = string.IsNullOrWhiteSpace(baseName) ? "image.jpg" : $"{baseName}.jpg";
                return (jpegName, "image/jpeg", resultBytes);
            }

            private static string? GetImageMimeType(string fileName)
            {
                return Path.GetExtension(fileName).ToLowerInvariant() switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".webp" => "image/webp",
                    ".gif" => "image/gif",
                    ".bmp" => "image/bmp",
                    _ => null
                };
            }

            private async Task TryAttachClipboardImageAsync()
            {
                if (_pendingImages.Count >= MaxPendingImages)
                {
                    SetStatus($"You can attach up to {MaxPendingImages} images per message.");
                    return;
                }

                var dataPackage = Clipboard.GetContent();
                if (dataPackage.Contains(StandardDataFormats.Bitmap))
                {
                    var bitmapRef = await dataPackage.GetBitmapAsync();
                    using var rawStream = await bitmapRef.OpenReadAsync();
                    var rawName = $"screenshot-{DateTime.Now:HHmmss}.png";
                    var (finalName, finalMime, bytes) = await EncodeOptimizedImageAsync(
                        rawStream,
                        rawName,
                        originalMime: null,
                        rawBytesIfLoaded: null);

                    if (bytes.Length > MaxImageBytes)
                    {
                        SetStatus("Pasted screenshot exceeds the 5 MB limit.");
                        return;
                    }

                    var dataUrl = $"data:{finalMime};base64,{Convert.ToBase64String(bytes)}";
                    _pendingImages.Add(new AiImageAttachment(finalName, finalMime, dataUrl, bytes.Length));
                    await RefreshAttachmentsStripAsync();
                    SetStatus($"Pasted {finalName} ({Math.Max(1, bytes.Length / 1024)} KB)");
                }
                else if (dataPackage.Contains(StandardDataFormats.StorageItems))
                {
                    var items = await dataPackage.GetStorageItemsAsync();
                    var addedAny = false;
                    foreach (var item in items)
                    {
                        if (_pendingImages.Count >= MaxPendingImages)
                        {
                            break;
                        }
                        if (item is IStorageFile file && GetImageMimeType(file.Name) is not null)
                        {
                            await AddStorageFileImageAsync(file);
                            addedAny = true;
                        }
                    }
                    if (addedAny)
                    {
                        await RefreshAttachmentsStripAsync();
                    }
                }
            }

            private async Task RefreshAttachmentsStripAsync()
            {
                AiAttachmentsStrip.Children.Clear();
                if (_pendingImages.Count == 0)
                {
                    AiAttachmentsScroll.Visibility = Visibility.Collapsed;
                    return;
                }

                AiAttachmentsScroll.Visibility = Visibility.Visible;
                for (var i = 0; i < _pendingImages.Count; i++)
                {
                    var attachment = _pendingImages[i];
                    var thumb = new Image
                    {
                        Width = 30,
                        Height = 30,
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill
                    };
                    try
                    {
                        var commaIndex = attachment.DataUrl.IndexOf(',');
                        if (commaIndex > 0)
                        {
                            var rawBytes = Convert.FromBase64String(attachment.DataUrl[(commaIndex + 1)..]);
                            using var mem = new InMemoryRandomAccessStream();
                            await mem.WriteAsync(rawBytes.AsBuffer());
                            mem.Seek(0);
                            var bmp = new BitmapImage();
                            await bmp.SetSourceAsync(mem);
                            thumb.Source = bmp;
                        }
                    }
                    catch
                    {
                        // Ignore preview decode errors; attachment metadata still remains attached.
                    }

                    var removeBtn = new Button
                    {
                        Width = 18,
                        Height = 18,
                        Padding = new Thickness(0),
                        MinWidth = 0,
                        MinHeight = 0,
                        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        Content = new FontIcon
                        {
                            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                            Glyph = "\uE711",
                            FontSize = 9,
                            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                                Windows.UI.Color.FromArgb(255, 180, 180, 180))
                        }
                    };
                    var capturedAttachment = attachment;
                    removeBtn.Click += async (_, _) =>
                    {
                        _pendingImages.Remove(capturedAttachment);
                        await RefreshAttachmentsStripAsync();
                    };

                    var chipContent = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            thumb,
                            new TextBlock
                            {
                                Text = attachment.FileName,
                                FontSize = 11,
                                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                                    Windows.UI.Color.FromArgb(255, 220, 220, 220)),
                                VerticalAlignment = VerticalAlignment.Center,
                                MaxWidth = 110,
                                TextTrimming = TextTrimming.CharacterEllipsis
                            },
                            removeBtn
                        }
                    };

                    AiAttachmentsStrip.Children.Add(new Border
                    {
                        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            Windows.UI.Color.FromArgb(255, 30, 30, 32)),
                        BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            Windows.UI.Color.FromArgb(255, 62, 62, 66)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(4)
                    ,
                        Child = chipContent
                    });
                }
            }

            private async void AiPromptBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
            {
                if (e.Key == VirtualKey.V)
                {
                    var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                        .HasFlag(CoreVirtualKeyStates.Down);
                    var altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
                        .HasFlag(CoreVirtualKeyStates.Down);
                    if (ctrlDown && !altDown)
                    {
                        try
                        {
                            var content = Clipboard.GetContent();
                            var hasBitmap = content.Contains(StandardDataFormats.Bitmap);
                            var hasImageFiles = false;
                            if (!hasBitmap && content.Contains(StandardDataFormats.StorageItems))
                            {
                                var items = await content.GetStorageItemsAsync();
                                hasImageFiles = items.Any(item =>
                                    item is IStorageFile f && GetImageMimeType(f.Name) is not null);
                            }
                            if (hasBitmap || hasImageFiles)
                            {
                                e.Handled = true;
                                await TryAttachClipboardImageAsync();
                                return;
                            }
                        }
                        catch
                        {
                            // Fall back to default paste behavior if clipboard cannot be inspected.
                        }
                    }
                }

                if (e.Key != VirtualKey.Enter)
                {
                    return;
                }

                var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(CoreVirtualKeyStates.Down);
                if (!shiftDown)
                {
                    e.Handled = true;
                    await SendAiPromptAsync();
                }
            }

            private async void AiSendButton_Click(object sender, RoutedEventArgs e)
            {
                if (_aiBusy)
                {
                    _aiTurnCts?.Cancel();
                    return;
                }
                await SendAiPromptAsync();
            }

            private async Task SendAiPromptAsync()
            {
                await _aiInitialization;
                await EnsureApiKeyLoadedAsync();
                var workspacePath = _workspacePath;
                var conversationId = _conversationId;
                var rawPrompt = AiPromptBox.Text.Trim();
                if (_aiBusy || (rawPrompt.Length == 0 && _pendingImages.Count == 0))
                {
                    return;
                }
                if (string.IsNullOrWhiteSpace(_aiSettings.EffectiveApiKey) &&
                    Uri.TryCreate(_aiSettings.EffectiveBaseUrl, UriKind.Absolute, out var apiUri) &&
                    apiUri.Host.Equals("integrate.api.nvidia.com", StringComparison.OrdinalIgnoreCase))
                {
                    const string keyMsg = "No NVIDIA API key is saved yet. Click the Settings (\u2699) icon above to paste your API key and click Test Connection.";
                    AddAiChatEntry("System", keyMsg);
                    SetStatus("Add your NVIDIA API key in AI Builder Settings.");
                    return;
                }

                var prompt = rawPrompt.Length > 0 ? rawPrompt : "Please inspect the attached image(s).";
                var attachedImages = _pendingImages.ToArray();
                _pendingImages.Clear();
                await RefreshAttachmentsStripAsync();

                var displayEntry = attachedImages.Length > 0
                    ? $"{prompt}\n\n[Attached: {string.Join(", ", attachedImages.Select(i => i.FileName))}]"
                    : prompt;

                AiPromptBox.Text = string.Empty;
                var userEntry = AddAiChatEntry("You", displayEntry, rawPrompt: prompt, attachments: attachedImages);
                SetAiLiveActivity("Thinking...");
                RequestChatScrollToBottom(force: true);
                _aiBusy = true;
                _revertingTurn = false;
                _aiTurnCts?.Dispose();
                _aiTurnCts = new CancellationTokenSource();
                var ct = _aiTurnCts.Token;

                AiSendButtonIcon.Glyph = "\uE71A";
                ToolTipService.SetToolTip(AiSendButton, "Stop");

                var (basePrompt, baseCompletion) = _conversationId is not null && _aiStorageReady
                    ? await _aiMemoryStore.GetUsageAsync(_conversationId)
                    : (0L, 0L);

                static string FormatLiveUsage(long inTok, long outTok, int liveOut) => liveOut > 0
                    ? $"Tokens \u00B7 in {inTok:N0} \u00B7 out {outTok:N0} (+~{liveOut:N0})"
                    : $"Tokens \u00B7 in {inTok:N0} \u00B7 out {outTok:N0}";

                var turnCompleted = false;
                AiChatEntry? streamingEntry = null;
                void UpdateStreamingBubble(string? partialText)
                {
                    if (string.IsNullOrWhiteSpace(partialText))
                    {
                        if (streamingEntry is not null)
                        {
                            _aiMessages.Remove(streamingEntry);
                            streamingEntry = null;
                        }
                        return;
                    }

                    if (streamingEntry is null)
                    {
                        streamingEntry = AddAiChatEntry("AIIDE", partialText);
                    }
                    else
                    {
                        streamingEntry.Content = partialText;
                        RequestChatScrollToBottom(force: false);
                    }
                }

                void CommitFinalAssistantMessage(string text)
                {
                    if (streamingEntry is not null)
                    {
                        streamingEntry.Content = text;
                        streamingEntry = null;
                        RequestChatScrollToBottom(force: false);
                    }
                    else
                    {
                        AddAiChatEntry("AIIDE", text);
                    }
                }

                AiUsageText.Text = FormatLiveUsage(basePrompt, baseCompletion, 0);

                try
                {
                    if (!string.IsNullOrWhiteSpace(workspacePath) &&
                        !string.IsNullOrWhiteSpace(conversationId) &&
                        _aiStorageReady)
                    {
                        var workingContext = BuildWorkingMemoryContext(workspacePath);
                        var dirtyPaths = _tabs
                            .Where(t => t.IsDirty)
                            .Select(t => Path.GetFullPath(t.Path))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var progress = new Progress<string>(status =>
                        {
                            if (!turnCompleted)
                            {
                                SetAiLiveActivity(status);
                            }
                        });
                        var result = await _aiAgent.SendAsync(
                            _aiSettings,
                            workspacePath,
                            conversationId,
                            _projectMemory,
                            prompt,
                            workingContext,
                            progress,
                            ct,
                            dirtyPaths,
                            attachedImages,
                            id => userEntry.StoredMessageId = id,
                            text => DispatcherQueue.TryEnqueue(() =>
                            {
                                if (!turnCompleted)
                                {
                                    UpdateStreamingBubble(text);
                                }
                            }),
                            (turnIn, turnOut, liveOut) => DispatcherQueue.TryEnqueue(() =>
                            {
                                if (!turnCompleted)
                                {
                                    AiUsageText.Text = FormatLiveUsage(basePrompt + turnIn, baseCompletion + turnOut, liveOut);
                                }
                            }));
                        turnCompleted = true;
                        SetAiLiveActivity(null);
                        foreach (var response in result.AssistantMessages)
                        {
                            CommitFinalAssistantMessage(response);
                        }

                        if (result.AutoAppliedEdits.Count > 0)
                        {
                            RefreshWorkspaceTree();
                            var updatedAnyOpenTab = false;
                            foreach (var edit in result.AutoAppliedEdits)
                            {
                                if (edit.IsDelete)
                                {
                                    CloseTabsForDeletedPath(edit.FullPath, edit.IsDirectory);
                                    await RecordEpisodicTraceAsync(
                                        workspacePath,
                                        "file_auto_deleted",
                                        $"Auto-deleted {edit.RelativePath}: {edit.Summary}",
                                        whatFailed: null,
                                        whatFixedIt: null,
                                        relatedFiles: [edit.RelativePath]);
                                    continue;
                                }

                                var openTab = _tabs.FirstOrDefault(tab =>
                                    string.Equals(tab.Path, edit.FullPath, StringComparison.OrdinalIgnoreCase));
                                if (openTab is not null && !openTab.IsDirty && File.Exists(edit.FullPath))
                                {
                                    var content = await File.ReadAllTextAsync(edit.FullPath);
                                    openTab.Content = content;
                                    openTab.IsDirty = false;
                                    PostEditorMessage(new { type = "replace", path = openTab.Path, content });
                                    updatedAnyOpenTab = true;
                                }

                                await RecordEpisodicTraceAsync(
                                    workspacePath,
                                    "edit_auto_applied",
                                    $"Auto-applied AI edit to {edit.RelativePath}: {edit.Summary}",
                                    whatFailed: null,
                                    whatFixedIt: null,
                                    relatedFiles: [edit.RelativePath]);
                            }

                            var lastWritten = result.AutoAppliedEdits.LastOrDefault(e => !e.IsDelete);
                            if (lastWritten is not null &&
                                !updatedAnyOpenTab &&
                                (_tabs.Count == 0 || !result.AutoAppliedEdits.Any(e =>
                                    !e.IsDelete &&
                                    _tabs.Any(t => string.Equals(t.Path, e.FullPath, StringComparison.OrdinalIgnoreCase)))))
                            {
                                if (File.Exists(lastWritten.FullPath))
                                {
                                    await OpenFileAsync(lastWritten.FullPath);
                                }
                            }
                            SetStatus($"Auto-applied {result.AutoAppliedEdits.Count} change(s).");
                        }

                        UpdatePendingEditUi(result.PendingEdit);
                        if (result.PendingEdit is not null)
                        {
                            await _aiMemoryStore.SavePendingEditAsync(workspacePath, result.PendingEdit);
                        }
                        await RefreshAiUsageAsync();
                        UpdateModelStatusText();
                    }
                    else
                    {
                        // Standalone chat mode when no workspace folder is open yet
                        SetAiLiveActivity("Thinking...");
                        var standaloneMessages = BuildStandaloneChatMessages(attachedImages);
                        var completion = await _nvidiaClient.CompleteAsync(
                            _aiSettings,
                            standaloneMessages,
                            includeTools: false,
                            ct,
                            onStreamProgress: status => DispatcherQueue.TryEnqueue(() =>
                            {
                                if (!turnCompleted)
                                {
                                    SetAiLiveActivity(status);
                                }
                            }),
                            onPartialContent: text => DispatcherQueue.TryEnqueue(() =>
                            {
                                if (!turnCompleted)
                                {
                                    UpdateStreamingBubble(text);
                                }
                            }),
                            onApproximateOutputTokens: approx => DispatcherQueue.TryEnqueue(() =>
                            {
                                if (!turnCompleted)
                                {
                                    AiUsageText.Text = FormatLiveUsage(basePrompt, baseCompletion, approx);
                                }
                            }));
                        turnCompleted = true;
                        SetAiLiveActivity(null);
                        var reply = string.IsNullOrWhiteSpace(completion.Content)
                            ? "The model returned no text. Check the endpoint/model settings and try again."
                            : completion.Content;
                        CommitFinalAssistantMessage(reply);
                        AiUsageText.Text = FormatLiveUsage(completion.PromptTokens, completion.CompletionTokens, 0);
                        UpdateModelStatusText();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    turnCompleted = true;
                    SetAiLiveActivity(null);
                    if (streamingEntry is not null && string.IsNullOrWhiteSpace(streamingEntry.Content))
                    {
                        _aiMessages.Remove(streamingEntry);
                        streamingEntry = null;
                    }
                    if (!_revertingTurn)
                    {
                        AddAiChatEntry("System", "Request cancelled.");
                        AiUsageText.Text = "Cancelled";
                    }
                }
                catch (Exception exception)
                {
                    turnCompleted = true;
                    SetAiLiveActivity(null);
                    if (streamingEntry is not null && string.IsNullOrWhiteSpace(streamingEntry.Content))
                    {
                        _aiMessages.Remove(streamingEntry);
                        streamingEntry = null;
                    }
                    AddAiChatEntry("AIIDE", $"Request failed: {exception.Message}");
                    AiUsageText.Text = "Error";
                    SetStatus($"AI request failed: {exception.Message}");
                }
                finally
                {
                    turnCompleted = true;
                    streamingEntry = null;
                    SetAiLiveActivity(null);
                    _aiBusy = false;
                    _revertingTurn = false;
                    AiSendButtonIcon.Glyph = "\uE724";
                    ToolTipService.SetToolTip(AiSendButton, "Send (Enter)");
                    RequestChatScrollToBottom(force: false);
                }
            }

            private IReadOnlyList<AiMessage> BuildStandaloneChatMessages(IReadOnlyList<AiImageAttachment>? activeImages = null)
            {
                var systemPrompt = $"You are AIIDE, a concise coding assistant.\nActive model: {_aiSettings.EffectiveModel}\nNo workspace folder is currently open, so answer directly without invoking workspace file tools.";
                if (TabList.SelectedItem is EditorTab activeTab)
                {
                    var preview = activeTab.Content.Length > 6000
                        ? activeTab.Content[..6000] + "\n... [truncated]"
                        : activeTab.Content;
                    systemPrompt += $"\n\nCurrently open file ({activeTab.Name}):\n```\n{preview}\n```";
                }

                var list = new List<AiMessage> { new("system", systemPrompt) };
                foreach (var entry in _aiMessages.TakeLast(20))
                {
                    if (entry.RoleLabel == "You")
                    {
                        list.Add(new AiMessage("user", entry.Content));
                    }
                    else if (entry.RoleLabel == "AIIDE" && !entry.Content.StartsWith("Request failed:", StringComparison.Ordinal))
                    {
                        list.Add(new AiMessage("assistant", entry.Content));
                    }
                }
                if (activeImages is { Count: > 0 } && list.Count > 1 && list[^1].Role == "user")
                {
                    list[^1] = list[^1] with { Images = activeImages };
                }
                return list;
            }

            private AiChatEntry AddAiChatEntry(
                string role,
                string content,
                long? storedMessageId = null,
                string? rawPrompt = null,
                IReadOnlyList<AiImageAttachment>? attachments = null)
            {
                var entry = new AiChatEntry(role, content, storedMessageId, rawPrompt, attachments);
                _aiMessages.Add(entry);
                RequestChatScrollToBottom(force: true);
                return entry;
            }

            private static string StripAttachedImageFooter(string content)
            {
                const string marker = "\n\n[Attached image(s): ";
                var index = content.LastIndexOf(marker, StringComparison.Ordinal);
                if (index >= 0 && content.EndsWith(']'))
                {
                    return content[..index];
                }
                return content;
            }

            private async void RevertChatMessageButton_Click(object sender, RoutedEventArgs e)
            {
                var entry = (sender as FrameworkElement)?.Tag as AiChatEntry;
                if (entry is null)
                {
                    return;
                }

                var index = _aiMessages.IndexOf(entry);
                if (index < 0)
                {
                    return;
                }

                if (_aiBusy)
                {
                    _revertingTurn = true;
                    _aiTurnCts?.Cancel();
                }

                var rewindFromId = _aiMessages
                    .Skip(index)
                    .Select(item => item.StoredMessageId)
                    .FirstOrDefault(id => id.HasValue);
                if (rewindFromId is { } fromId &&
                    _aiStorageReady &&
                    !string.IsNullOrWhiteSpace(_conversationId))
                {
                    try
                    {
                        await _aiMemoryStore.DeleteMessagesFromIdAsync(_conversationId, fromId);
                    }
                    catch (Exception exception)
                    {
                        SetStatus($"Could not rewind stored conversation: {exception.Message}");
                    }
                }

                for (var i = _aiMessages.Count - 1; i >= index; i--)
                {
                    _aiMessages.RemoveAt(i);
                }

                if (_aiAgent.PendingEdit is { } pending)
                {
                    if (!string.IsNullOrWhiteSpace(_workspacePath) && _aiStorageReady)
                    {
                        try
                        {
                            await _aiMemoryStore.DeletePendingEditAsync(_workspacePath);
                        }
                        catch
                        {
                            // Best effort cleanup when rewinding chat.
                        }
                    }
                    _aiAgent.DiscardPendingEdit(pending);
                    UpdatePendingEditUi(null);
                }

                AiPromptBox.Text = entry.RawPrompt;
                _pendingImages.Clear();
                if (entry.Attachments.Count > 0)
                {
                    _pendingImages.AddRange(entry.Attachments);
                }
                await RefreshAttachmentsStripAsync();

                SetAiLiveActivity(null);
                await RefreshAiUsageAsync();
                UpdateAiEmptyState();
                AiPromptBox.SelectionStart = AiPromptBox.Text.Length;
                AiPromptBox.Focus(FocusState.Programmatic);
                SetStatus("Reverted chat to selected prompt.");
            }

            private void SetAiLiveActivity(string? statusText)
            {
                if (string.IsNullOrWhiteSpace(statusText))
                {
                    AiLiveProgressRing.IsActive = false;
                    AiLiveActivityCard.Visibility = Visibility.Collapsed;
                    UpdateAiEmptyState();
                    return;
                }

                AiLiveActivityText.Text = statusText;
                AiLiveProgressRing.IsActive = true;
                AiLiveActivityCard.Visibility = Visibility.Visible;
                AiEmptyStatePanel.Visibility = Visibility.Collapsed;
                RequestChatScrollToBottom(force: false);
            }

            private void RequestChatScrollToBottom(bool force = true)
            {
                if (force)
                {
                    _stickChatToBottom = true;
                    _forceScrollToBottomPending = true;
                }
                else if (!_stickChatToBottom && !_forceScrollToBottomPending)
                {
                    return;
                }

                DispatcherQueue.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    ScrollChatToBottomImmediate);
            }

            private void ScrollChatToBottomImmediate()
            {
                if (!_stickChatToBottom && !_forceScrollToBottomPending)
                {
                    return;
                }

                _programmaticChatScroll = true;
                try
                {
                    AiChatScroll.UpdateLayout();
                    AiChatScroll.ChangeView(
                        horizontalOffset: null,
                        verticalOffset: Math.Max(AiChatScroll.ScrollableHeight, AiChatContentPanel.ActualHeight),
                        zoomFactor: null,
                        disableAnimation: true);
                }
                finally
                {
                    _forceScrollToBottomPending = false;
                    _programmaticChatScroll = false;
                }
            }

            private void AiChatContentPanel_SizeChanged(object sender, SizeChangedEventArgs e)
            {
                if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5 &&
                    (_stickChatToBottom || _forceScrollToBottomPending))
                {
                    RequestChatScrollToBottom(force: _forceScrollToBottomPending);
                }
            }

            private void AiChatScroll_SizeChanged(object sender, SizeChangedEventArgs e)
            {
                if (_stickChatToBottom && Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5)
                {
                    RequestChatScrollToBottom(force: false);
                }
            }

            private void AiChatScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
            {
                if (_programmaticChatScroll || _forceScrollToBottomPending)
                {
                    return;
                }

                _stickChatToBottom = AiChatScroll.ScrollableHeight <= 0 ||
                                     (AiChatScroll.ScrollableHeight - AiChatScroll.VerticalOffset) <= 48.0;
            }

            private WorkingMemoryContext BuildWorkingMemoryContext(string workspacePath)
            {
                var openTabs = _tabs
                    .Select(tab =>
                    {
                        var rel = Path.GetRelativePath(workspacePath, tab.Path).Replace('\\', '/');
                        return tab.IsDirty ? $"* {rel}" : rel;
                    })
                    .ToArray();

                string? activePath = null;
                var activeDirty = false;
                string? activePreview = null;
                if (TabList.SelectedItem is EditorTab activeTab)
                {
                    activePath = Path.GetRelativePath(workspacePath, activeTab.Path).Replace('\\', '/');
                    activeDirty = activeTab.IsDirty;
                    activePreview = activeTab.Content.Length > 6000
                        ? activeTab.Content[..6000] + "\n... [truncated]"
                        : activeTab.Content;
                }

                var recentTerminal = GetActiveTerminalRecentText(4000);

                return new WorkingMemoryContext(
                    activePath,
                    activeDirty,
                    activePreview,
                    openTabs,
                    recentTerminal);
            }

            private async Task RefreshAiUsageAsync()
            {
                if (_conversationId is null)
                {
                    AiUsageText.Text = "Ready";
                    return;
                }
                var usage = await _aiMemoryStore.GetUsageAsync(_conversationId);
                var usageText = $"Tokens \u00B7 in {usage.Prompt:N0} \u00B7 out {usage.Completion:N0}";
                if (!string.IsNullOrWhiteSpace(_workspacePath))
                {
                    var (workspaceKey, _) = WorkspaceIdentity.Compute(_workspacePath);
                    var activeCheckpoint = await _aiMemoryStore.GetActiveCheckpointAsync(workspaceKey);
                    if (activeCheckpoint is not null)
                    {
                        usageText += $" \u00B7 Checkpoint: {activeCheckpoint.TaskTitle}";
                    }
                }
                AiUsageText.Text = usageText;
            }

            private void CloseTabsForDeletedPath(string fullPath, bool isDirectory)
            {
                var dirPrefix = fullPath + Path.DirectorySeparatorChar;
                var toRemove = _tabs
                    .Where(tab => string.Equals(tab.Path, fullPath, StringComparison.OrdinalIgnoreCase) ||
                                  (isDirectory && tab.Path.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                if (toRemove.Count == 0)
                {
                    return;
                }

                foreach (var tab in toRemove)
                {
                    _tabs.Remove(tab);
                    if (_editorReady)
                    {
                        PostEditorMessage(new { type = "close", path = tab.Path });
                    }
                }

                if (_tabs.Count > 0)
                {
                    if (TabList.SelectedItem is not EditorTab)
                    {
                        TabList.SelectedItem = _tabs[^1];
                    }
                }
                else
                {
                    MenuSave.IsEnabled = false;
                    UpdateEditorStatus(null);
                    UpdateWelcomeVisibility();
                }
            }

            private void UpdatePendingEditUi(PendingFileEdit? edit)
            {
                if (edit is null)
                {
                    PendingEditPanel.Visibility = Visibility.Collapsed;
                    return;
                }

                PendingEditLabel.Text = edit.IsDelete
                    ? $"Delete {(edit.IsDirectory ? "folder" : "file")}: {edit.RelativePath}\n{edit.Summary}"
                    : $"{edit.RelativePath}\n{edit.Summary}";
                PendingEditPanel.Visibility = Visibility.Visible;
                RequestChatScrollToBottom(force: false);
            }

            private async void ReviewPendingEditButton_Click(object sender, RoutedEventArgs e)
            {
                var edit = _aiAgent.PendingEdit;
                if (edit is null)
                {
                    UpdatePendingEditUi(null);
                    return;
                }

                var dirPrefix = edit.FullPath + Path.DirectorySeparatorChar;
                var existingDirtyTab = _tabs.FirstOrDefault(tab =>
                    tab.IsDirty &&
                    (string.Equals(tab.Path, edit.FullPath, StringComparison.OrdinalIgnoreCase) ||
                     (edit.IsDirectory && tab.Path.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))));
                if (existingDirtyTab is not null)
                {
                    SetStatus($"Save or discard your unsaved edits to {existingDirtyTab.Name} before applying the AI proposal.");
                    return;
                }

                var originalBox = new TextBox
                {
                    Text = edit.OriginalContent ?? "(This file will be created.)",
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.NoWrap,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Code"),
                    Height = 140
                };
                ContentDialog dialog;
                if (edit.IsDelete)
                {
                    dialog = new ContentDialog
                    {
                        Title = $"Review deletion \u00B7 {edit.RelativePath}",
                        PrimaryButtonText = "Delete",
                        CloseButtonText = "Keep Pending",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = RootGrid.XamlRoot,
                        Content = new StackPanel
                        {
                            Spacing = 8,
                            Children =
                            {
                                new TextBlock { Text = edit.Summary, TextWrapping = TextWrapping.Wrap },
                                new TextBlock
                                {
                                    Text = "This item will be permanently deleted from the workspace.",
                                    TextWrapping = TextWrapping.Wrap,
                                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                                        Windows.UI.Color.FromArgb(255, 244, 135, 113))
                                },
                                new TextBlock { Text = "Current contents" },
                                originalBox
                            }
                        }
                    };
                }
                else
                {
                    var proposedBox = new TextBox
                    {
                        Text = edit.NewContent,
                        IsReadOnly = true,
                        AcceptsReturn = true,
                        TextWrapping = TextWrapping.NoWrap,
                        FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Code"),
                        Height = 180
                    };
                    dialog = new ContentDialog
                    {
                        Title = $"Review change \u00B7 {edit.RelativePath}",
                        PrimaryButtonText = "Apply",
                        CloseButtonText = "Keep Pending",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = RootGrid.XamlRoot,
                        Content = new StackPanel
                        {
                            Spacing = 8,
                            Children =
                            {
                                new TextBlock { Text = edit.Summary, TextWrapping = TextWrapping.Wrap },
                                new TextBlock { Text = "Current file" },
                                originalBox,
                                new TextBlock { Text = "Proposed file" },
                                proposedBox
                            }
                        }
                    };
                }

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                try
                {
                    await _aiAgent.ApplyPendingEditAsync(edit, CancellationToken.None);
                    UpdatePendingEditUi(null);
                    RefreshWorkspaceTree();

                    if (edit.IsDelete)
                    {
                        CloseTabsForDeletedPath(edit.FullPath, edit.IsDirectory);
                    }
                    else
                    {
                        var openTab = _tabs.FirstOrDefault(tab =>
                            string.Equals(tab.Path, edit.FullPath, StringComparison.OrdinalIgnoreCase));
                        if (openTab is not null)
                        {
                            var content = await File.ReadAllTextAsync(edit.FullPath);
                            openTab.Content = content;
                            openTab.IsDirty = false;
                            PostEditorMessage(new { type = "replace", path = openTab.Path, content });
                        }
                        else
                        {
                            await OpenFileAsync(edit.FullPath);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(_workspacePath))
                    {
                        try
                        {
                            await _aiMemoryStore.DeletePendingEditAsync(_workspacePath);
                        }
                        catch (Exception exception)
                        {
                            SetStatus($"The change was applied, but its saved review record could not be cleared: {exception.Message}");
                            return;
                        }

                        await RecordEpisodicTraceAsync(
                            _workspacePath,
                            edit.IsDelete ? "file_deleted" : "edit_applied",
                            edit.IsDelete
                                ? $"Deleted {edit.RelativePath}: {edit.Summary}"
                                : $"Applied AI edit to {edit.RelativePath}: {edit.Summary}",
                            whatFailed: null,
                            whatFixedIt: null,
                            relatedFiles: [edit.RelativePath]);
                    }

                    AddAiChatEntry("AIIDE", edit.IsDelete
                        ? $"Deleted {edit.RelativePath}."
                        : $"Applied the reviewed change to {edit.RelativePath}.");
                    SetStatus(edit.IsDelete
                        ? $"Deleted {edit.RelativePath}"
                        : $"Applied AI proposal to {edit.RelativePath}");
                }
                catch (Exception exception)
                {
                    AddAiChatEntry("AIIDE", $"Could not apply {edit.RelativePath}: {exception.Message}");
                    SetStatus($"Could not apply AI proposal: {exception.Message}");
                }
            }

            private async void DiscardPendingEditButton_Click(object sender, RoutedEventArgs e)
            {
                if (_aiAgent.PendingEdit is { } edit)
                {
                    if (!string.IsNullOrWhiteSpace(_workspacePath))
                    {
                        try
                        {
                            await _aiMemoryStore.DeletePendingEditAsync(_workspacePath);
                        }
                        catch (Exception exception)
                        {
                            SetStatus($"Could not discard the saved AI proposal: {exception.Message}");
                            return;
                        }
                    }
                    _aiAgent.DiscardPendingEdit(edit);
                    AddAiChatEntry("AIIDE", $"Discarded the proposal for {edit.RelativePath}.");
                    if (!string.IsNullOrWhiteSpace(_workspacePath))
                    {
                        await RecordEpisodicTraceAsync(
                            _workspacePath,
                            "edit_discarded",
                            $"Discarded AI edit for {edit.RelativePath}: {edit.Summary}",
                            whatFailed: null,
                            whatFixedIt: null,
                            relatedFiles: [edit.RelativePath]);
                    }
                }
                UpdatePendingEditUi(null);
                SetStatus("Pending AI proposal discarded.");
            }
}
