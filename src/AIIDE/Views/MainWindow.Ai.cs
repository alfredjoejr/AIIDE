using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AIIDE.Views;

public sealed partial class MainWindow : Window
{
    private async Task InitializeAiAsync()
    {
        try
        {
            await _aiMemoryStore.InitializeAsync();
            _aiSettings = await _aiSettingsStore.LoadAsync();
            _aiStorageReady = true;
            AiUsageText.Text = "Open a folder to start";
            UpdateModelStatusText();
        }
        catch (Exception exception)
        {
            SetStatus($"AI storage could not start: {exception.Message}");
            AiUsageText.Text = "AI storage unavailable";
        }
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
        var modelName = string.IsNullOrWhiteSpace(_aiSettings.Model)
            ? "No model"
            : _aiSettings.Model;
        var backend = _aiSettings.HasSupabaseSession
            ? "SQLite + Supabase"
            : "Local SQLite";
        ModelStatusText.Text = string.IsNullOrWhiteSpace(syncSuffix)
            ? $"{modelName} Â· {backend}"
            : $"{modelName} Â· {syncSuffix}";
    }

    private async Task LoadProjectAiAsync(string workspacePath)
    {
        await _aiInitialization;
        if (!_aiStorageReady)
        {
            return;
        }

        try
        {
            _aiAgent.SetWorkspace(workspacePath);
            _conversationId = null;
            _aiMessages.Clear();
            _conversationId = await _aiMemoryStore.GetOrCreateConversationIdAsync(workspacePath);
            _projectMemory = await _aiMemoryStore.GetProjectMemoryAsync(workspacePath);

            var history = await _aiMemoryStore.GetRecentMessagesAsync(_conversationId);
            foreach (var message in history)
            {
                if (message.Role == "user" && message.Content is not null)
                {
                    AddAiChatEntry("You", message.Content);
                }
                else if (message.Role == "assistant" &&
                         message.ToolCallsJson is null &&
                         !string.IsNullOrWhiteSpace(message.Content))
                {
                    AddAiChatEntry("AIIDE", message.Content);
                }
            }
            var savedEdit = await _aiMemoryStore.GetPendingEditAsync(workspacePath);
            if (savedEdit is not null)
            {
                _aiAgent.RestorePendingEdit(savedEdit);
                UpdatePendingEditUi(savedEdit);
            }

            await RefreshAiUsageAsync();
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
                _aiSettings.Model,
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
                var showPanel = AiPanel.Visibility != Visibility.Visible;
                AiPanel.Visibility = showPanel ? Visibility.Visible : Visibility.Collapsed;
                AiColumn.Width = new GridLength(showPanel ? 360 : 0);
                AiBuilderButton.Content = showPanel ? "Hide AI" : "AI Builder";
            }

            private async void AiSettingsButton_Click(object sender, RoutedEventArgs e)
            {
                await _aiInitialization;
                var baseUrlBox = new TextBox
                {
                    Header = "API base URL",
                    Text = _aiSettings.BaseUrl,
                    PlaceholderText = "https://integrate.api.nvidia.com/v1"
                };
                var modelBox = new TextBox
                {
                    Header = "Chat model (switch anytime â€” memory is model-agnostic)",
                    Text = _aiSettings.Model,
                    PlaceholderText = "nvidia/nemotron-3-ultra-550b-a55b"
                };
                var embeddingModelBox = new TextBox
                {
                    Header = "Embedding model (optional, enables pgvector + local vector search)",
                    Text = _aiSettings.EmbeddingModel,
                    PlaceholderText = "e.g. nvidia/nv-embedqa-e5-v5"
                };
                var apiKeyBox = new PasswordBox
                {
                    Header = "API key / bearer token",
                    PlaceholderText = "Leave blank to keep the saved key"
                };
                var savedKeyLabel = new TextBlock
                {
                    Text = string.IsNullOrEmpty(_aiSettings.ApiKey)
                        ? "No API key is saved."
                        : "A key is saved encrypted for your Windows user.",
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Windows.UI.Color.FromArgb(255, 160, 160, 160))
                };
                var clearKeyBox = new CheckBox { Content = "Remove the saved API key" };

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
                        baseUrlBox,
                        modelBox,
                        embeddingModelBox,
                        apiKeyBox,
                        savedKeyLabel,
                        clearKeyBox,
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
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = contentPanel
                    }
                };

                void UpdateValidity()
                {
                    var endpointError = ValidateApiBaseUrl(baseUrlBox.Text);
                    var sbUrlError = string.IsNullOrWhiteSpace(supabaseUrlBox.Text)
                        ? null
                        : ValidateHttpsOnlyUrl(supabaseUrlBox.Text);
                    settingsError.Text = endpointError
                        ?? sbUrlError
                        ?? (string.IsNullOrWhiteSpace(modelBox.Text) ? "Enter a model name." : string.Empty);
                    dialog.IsPrimaryButtonEnabled = settingsError.Text.Length == 0;
                }

                baseUrlBox.TextChanged += (_, _) => UpdateValidity();
                modelBox.TextChanged += (_, _) => UpdateValidity();
                supabaseUrlBox.TextChanged += (_, _) => UpdateValidity();
                UpdateValidity();

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                var clearKey = clearKeyBox.IsChecked == true;
                var updatedKey = clearKey
                    ? string.Empty
                    : string.IsNullOrWhiteSpace(apiKeyBox.Password)
                        ? _aiSettings.ApiKey
                        : apiKeyBox.Password.Trim();
                var updatedSettings = _aiSettings with
                {
                    BaseUrl = baseUrlBox.Text.Trim(),
                    Model = modelBox.Text.Trim(),
                    EmbeddingModel = embeddingModelBox.Text.Trim(),
                    ApiKey = updatedKey,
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
                    await _aiSettingsStore.SaveAsync(updatedSettings, clearKey);
                    _aiSettings = updatedSettings;
                    UpdateModelStatusText();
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
                return "Use HTTPS for remote endpoints; HTTP is allowed only for a local NIM service.";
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
                        ? $"Workspace: {workspaceName} ({workspaceKey}) Â· Cloud sync connected"
                        : $"Workspace: {workspaceName} ({workspaceKey}) Â· Local SQLite",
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
                        new TextBlock { Text = "Layer 1 Â· Working Memory (single-session context, open tabs, terminal, rolling summary)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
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
                        new TextBlock { Text = "Layer 2 Â· Project Rules (permanent per repo)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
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
                        new TextBlock { Text = "Layer 3 Â· Semantic Memory (cross-session hybrid search)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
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
                        new TextBlock { Text = "Layer 4 Â· Episodic Traces & Task Checkpoints", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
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
                    workingStatsText.Text = $"Messages: {count} Â· Tokens: in {usage.Prompt:N0} / out {usage.Completion:N0} Â· Open tabs: {_tabs.Count}" +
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
                        var modelLabel = string.IsNullOrWhiteSpace(item.SourceModel) ? "" : $" Â· {item.SourceModel}";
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
                                        Text = $"[{item.Category} Â· {scopeLabel}{modelLabel} Â· {syncLabel}] {item.Title}",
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
                                      (string.IsNullOrWhiteSpace(trace.SourceModel) ? "" : $" Â· {trace.SourceModel}") +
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
                            _aiSettings.Model,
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
                            $"Supabase sync complete Â· pushed ({sync.PushedSemantic} sem, {sync.PushedEpisodic} ep, {sync.PushedCheckpoints} cp) Â· pulled ({sync.PulledSemantic} sem, {sync.PulledEpisodic} ep, {sync.PulledCheckpoints} cp).";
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
                        MinWidth = 540,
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
                                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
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

            private async void AiSendButton_Click(object sender, RoutedEventArgs e)
            {
                await SendAiPromptAsync();
            }

            private async Task SendAiPromptAsync()
            {
                var workspacePath = _workspacePath;
                var conversationId = _conversationId;
                var prompt = AiPromptBox.Text.Trim();
                if (_aiBusy || prompt.Length == 0)
                {
                    return;
                }
                if (string.IsNullOrWhiteSpace(workspacePath) || string.IsNullOrWhiteSpace(conversationId))
                {
                    SetStatus("Open a workspace before sending an AI request.");
                    return;
                }
                if (!_aiStorageReady)
                {
                    SetStatus("AI storage is unavailable.");
                    return;
                }
                if (string.IsNullOrWhiteSpace(_aiSettings.ApiKey) &&
                    Uri.TryCreate(_aiSettings.BaseUrl, UriKind.Absolute, out var apiUri) &&
                    apiUri.Host.Equals("integrate.api.nvidia.com", StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus("Add your NVIDIA API key in AI Builder Settings.");
                    return;
                }

                AiPromptBox.Text = string.Empty;
                AddAiChatEntry("You", prompt);
                _aiBusy = true;
                AiSendButton.IsEnabled = false;
                try
                {
                    var workingContext = BuildWorkingMemoryContext(workspacePath);
                    var progress = new Progress<string>(status => AiUsageText.Text = status);
                    var result = await _aiAgent.SendAsync(
                        _aiSettings,
                        workspacePath,
                        conversationId,
                        _projectMemory,
                        prompt,
                        workingContext,
                        progress,
                        CancellationToken.None);
                    foreach (var response in result.AssistantMessages)
                    {
                        AddAiChatEntry("AIIDE", response);
                    }
                    UpdatePendingEditUi(result.PendingEdit);
                    if (result.PendingEdit is not null)
                    {
                        await _aiMemoryStore.SavePendingEditAsync(workspacePath, result.PendingEdit);
                    }
                    await RefreshAiUsageAsync();
                    UpdateModelStatusText();
                }
                catch (Exception exception)
                {
                    AddAiChatEntry("AIIDE", $"Request failed: {exception.Message}");
                    SetStatus($"AI request failed: {exception.Message}");
                }
                finally
                {
                    _aiBusy = false;
                    AiSendButton.IsEnabled = true;
                }
            }

            private void AddAiChatEntry(string role, string content)
            {
                _aiMessages.Add(new AiChatEntry(role, content));
                DispatcherQueue.TryEnqueue(() => AiChatScroll.ChangeView(
                    horizontalOffset: null,
                    verticalOffset: AiChatScroll.ScrollableHeight,
                    zoomFactor: null));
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

                var terminalText = TerminalOutput.Text;
                string? recentTerminal = null;
                if (!string.IsNullOrWhiteSpace(terminalText))
                {
                    recentTerminal = terminalText.Length > 4000
                        ? terminalText[^4000..]
                        : terminalText;
                }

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
                    AiUsageText.Text = "Open a folder to start";
                    return;
                }
                var usage = await _aiMemoryStore.GetUsageAsync(_conversationId);
                var usageText = $"Tokens Â· in {usage.Prompt:N0} Â· out {usage.Completion:N0}";
                if (!string.IsNullOrWhiteSpace(_workspacePath))
                {
                    var (workspaceKey, _) = WorkspaceIdentity.Compute(_workspacePath);
                    var activeCheckpoint = await _aiMemoryStore.GetActiveCheckpointAsync(workspaceKey);
                    if (activeCheckpoint is not null)
                    {
                        usageText += $" Â· Checkpoint: {activeCheckpoint.TaskTitle}";
                    }
                }
                AiUsageText.Text = usageText;
            }

            private void UpdatePendingEditUi(PendingFileEdit? edit)
            {
                if (edit is null)
                {
                    PendingEditPanel.Visibility = Visibility.Collapsed;
                    return;
                }

                PendingEditLabel.Text = $"{edit.RelativePath}\n{edit.Summary}";
                PendingEditPanel.Visibility = Visibility.Visible;
            }

            private async void ReviewPendingEditButton_Click(object sender, RoutedEventArgs e)
            {
                var edit = _aiAgent.PendingEdit;
                if (edit is null)
                {
                    UpdatePendingEditUi(null);
                    return;
                }

                var existingTab = _tabs.FirstOrDefault(tab =>
                    string.Equals(tab.Path, edit.FullPath, StringComparison.OrdinalIgnoreCase));
                if (existingTab?.IsDirty == true)
                {
                    SetStatus($"Save or discard your unsaved edits to {edit.RelativePath} before applying the AI proposal.");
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
                var proposedBox = new TextBox
                {
                    Text = edit.NewContent,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.NoWrap,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Code"),
                    Height = 180
                };
                var dialog = new ContentDialog
                {
                    Title = $"Review change Â· {edit.RelativePath}",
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

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                try
                {
                    await _aiAgent.ApplyPendingEditAsync(edit, CancellationToken.None);
                    UpdatePendingEditUi(null);
                    RefreshWorkspaceTree();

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

                    if (!string.IsNullOrWhiteSpace(_workspacePath))
                    {
                        try
                        {
                            await _aiMemoryStore.DeletePendingEditAsync(_workspacePath);
                        }
                        catch (Exception exception)
                        {
                            SetStatus($"The edit was applied, but its saved review record could not be cleared: {exception.Message}");
                            return;
                        }

                        await RecordEpisodicTraceAsync(
                            _workspacePath,
                            "edit_applied",
                            $"Applied AI edit to {edit.RelativePath}: {edit.Summary}",
                            whatFailed: null,
                            whatFixedIt: null,
                            relatedFiles: [edit.RelativePath]);
                    }

                    AddAiChatEntry("AIIDE", $"Applied the reviewed change to {edit.RelativePath}.");
                    SetStatus($"Applied AI proposal to {edit.RelativePath}");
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
