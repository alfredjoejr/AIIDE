using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AIIDE.Views;

public sealed partial class MainWindow : Window
{
    private readonly ObservableCollection<EditorTab> _tabs = [];
    private readonly ObservableCollection<ExplorerEntry> _visibleEntries = [];
    private readonly ObservableCollection<AiChatEntry> _aiMessages = [];
    private readonly List<ExplorerEntry> _rootEntries = [];
    private readonly AiSettingsStore _aiSettingsStore = new();
    private readonly AiMemoryStore _aiMemoryStore = new();
    private readonly NvidiaChatClient _nvidiaClient = new();
    private readonly SupabaseMemoryClient _supabaseClient = new();
    private readonly SemaphoreSlim _webViewInitLock = new(1, 1);
    private readonly AiCodingAgent _aiAgent;
    private readonly Task _aiInitialization;
    private string? _workspacePath;
    private string? _conversationId;
    private string _projectMemory = string.Empty;
    private bool _aiStorageReady;
    private bool _aiBusy;
    private bool _editorReady;
    private bool _inlineCreateIsDirectory;
    private string? _inlineCreateTargetDir;
    private bool _inlineCreateCommitting;
    private AiProviderSettings _aiSettings = AiProviderSettings.Default;

    public ObservableCollection<EditorTab> Tabs => _tabs;
    public ObservableCollection<AiChatEntry> AiMessages => _aiMessages;

    public MainWindow()
    {
        InitializeComponent();
        FileList.ItemsSource = _visibleEntries;
        _aiAgent = new AiCodingAgent(_aiMemoryStore, _nvidiaClient, _supabaseClient);
        _aiAgent.SetSessionRefreshCallback(OnSupabaseSessionRefreshedAsync);
        _aiInitialization = InitializeAiAsync();
        InitializeShell();
        InitializeEditor();
        InitializeTerminal();
        _ = RestoreLastWorkspaceOnStartupAsync();
    }

    private async void InitializeEditor()
    {
        try
        {
            var assetsPath = Path.Combine(AppContext.BaseDirectory, "WebAssets");
            if (!File.Exists(Path.Combine(assetsPath, "editor.html")))
            {
                EditorFallback.Text = "Editor assets are missing. Run npm install and npm run copy:monaco.";
                SetStatus("Monaco assets are missing.");
                return;
            }

            await _webViewInitLock.WaitAsync();
            try
            {
                await EditorWebView.EnsureCoreWebView2Async();
            }
            finally
            {
                _webViewInitLock.Release();
            }
            EditorWebView.DefaultBackgroundColor = Windows.UI.Color.FromArgb(255, 31, 31, 31);
            EditorWebView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
            EditorWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "aiide.local",
                assetsPath,
                CoreWebView2HostResourceAccessKind.Allow);
            EditorWebView.CoreWebView2.Navigate("https://aiide.local/editor.html");
        }
        catch (Exception exception)
        {
            var reason = FirstMessageLine(exception.Message);
            EditorFallback.Text = $"The editor could not start: {reason}";
            SetStatus($"Editor initialization failed: {reason}");
        }
    }

    private static string FirstMessageLine(string message)
    {
        var lines = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines[0] : message;
    }

    private async void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_aiBusy)
        {
            SetStatus("Wait for the current AI request to finish before switching workspaces.");
            return;
        }

        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return;
        }

        await OpenWorkspaceFolderAsync(folder.Path);
    }

    public async Task<bool> OpenWorkspaceFolderAsync(
        string folderPath,
        bool promptOnUnsaved = true,
        bool persistWorkspace = true,
        bool isStartupRestore = false)
    {
        if (_aiBusy)
        {
            SetStatus("Wait for the current AI request to finish before switching workspaces.");
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(folderPath.Trim());
        }
        catch
        {
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            await RemoveStaleRecentWorkspaceAsync(fullPath);
            SetStatus($"Folder no longer exists: {fullPath}");
            return false;
        }

        if (string.Equals(_workspacePath, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var hasDirtyTabs = _tabs.Any(tab => tab.IsDirty);
        var hasPendingAiEdit = _aiAgent.PendingEdit is not null;
        if (promptOnUnsaved && (hasDirtyTabs || hasPendingAiEdit))
        {
            var dialog = new ContentDialog
            {
                Title = "Discard unsaved changes?",
                Content = "Opening another folder will close dirty editor tabs and discard any pending AI edit.",
                PrimaryButtonText = "Discard",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return false;
            }
        }

        var oldWorkspacePath = _workspacePath;
        if (_aiAgent.PendingEdit is { } pendingEdit)
        {
            PendingEditPanel.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(oldWorkspacePath) && _aiStorageReady)
            {
                try
                {
                    await _aiMemoryStore.DeletePendingEditAsync(oldWorkspacePath);
                }
                catch (Exception exception)
                {
                    PendingEditPanel.Visibility = Visibility.Visible;
                    SetStatus($"Could not discard the saved AI proposal: {exception.Message}");
                    return false;
                }
            }
            _aiAgent.DiscardPendingEdit(pendingEdit);
        }

        foreach (var tab in _tabs)
        {
            if (_editorReady)
            {
                PostEditorMessage(new { type = "close", path = tab.Path });
            }
        }

        _workspacePath = fullPath;
        var folderName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(folderName))
        {
            folderName = fullPath;
        }
        WorkspaceLabel.Text = folderName.ToUpperInvariant();
        CommandCenterText.Text = folderName;
        NewFileButton.IsEnabled = true;
        NewFolderButton.IsEnabled = true;
        InlineCreatePanel.Visibility = Visibility.Collapsed;
        _forceWelcome = false;
        UpdateExplorerEmptyState();
        _tabs.Clear();
        _rootEntries.Clear();
        _visibleEntries.Clear();
        UpdateWelcomeVisibility();

        try
        {
            _rootEntries.AddRange(ReadDirectoryEntries(_workspacePath, 0));
            RefreshVisibleEntries();

            SetStatus($"Opened {_workspacePath}");
            if (!_terminalWebReady)
            {
                _pendingTerminalDirectory = _workspacePath;
            }
            else if (isStartupRestore && _terminalSessions.Count == 1 && _terminalCounter == 1)
            {
                var initialId = _terminalSessions[0].Id;
                KillTerminalSession(initialId);
                CreateTerminalSession(workingDirectory: _workspacePath);
            }
            else
            {
                CreateTerminalSession(workingDirectory: _workspacePath);
            }

            var updatedRecents = BuildUpdatedRecentWorkspaces(_aiSettings.RecentWorkspaces, fullPath);
            _aiSettings = _aiSettings with
            {
                LastWorkspacePath = fullPath,
                RecentWorkspaces = updatedRecents
            };
            UpdateRecentWorkspacesUi();
            if (persistWorkspace && _aiStorageReady)
            {
                await _aiSettingsStore.SavePreferencesOnlyAsync(_aiSettings);
            }

            await LoadProjectAiAsync(_workspacePath);
            return true;
        }
        catch (Exception exception)
        {
            SetStatus($"Could not read folder: {exception.Message}");
            return false;
        }
    }

    private async Task CloseWorkspaceFolderAsync()
    {
        if (_aiBusy)
        {
            SetStatus("Wait for the current AI request to finish before closing the folder.");
            return;
        }
        if (string.IsNullOrWhiteSpace(_workspacePath))
        {
            return;
        }

        var hasDirtyTabs = _tabs.Any(tab => tab.IsDirty);
        var hasPendingAiEdit = _aiAgent.PendingEdit is not null;
        if (hasDirtyTabs || hasPendingAiEdit)
        {
            var dialog = new ContentDialog
            {
                Title = "Discard unsaved changes?",
                Content = "Closing the folder will close dirty editor tabs and discard any pending AI edit.",
                PrimaryButtonText = "Discard",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }

        if (_aiAgent.PendingEdit is { } pendingEdit)
        {
            PendingEditPanel.Visibility = Visibility.Collapsed;
            if (_aiStorageReady)
            {
                try
                {
                    await _aiMemoryStore.DeletePendingEditAsync(_workspacePath);
                }
                catch
                {
                    // Best effort cleanup on explicit folder close.
                }
            }
            _aiAgent.DiscardPendingEdit(pendingEdit);
        }

        foreach (var tab in _tabs)
        {
            if (_editorReady)
            {
                PostEditorMessage(new { type = "close", path = tab.Path });
            }
        }

        _workspacePath = null;
        _conversationId = null;
        _projectMemory = string.Empty;
        _tabs.Clear();
        _rootEntries.Clear();
        _visibleEntries.Clear();
        _aiMessages.Clear();
        WorkspaceLabel.Text = "NO FOLDER OPENED";
        CommandCenterText.Text = "AIIDE";
        NewFileButton.IsEnabled = false;
        NewFolderButton.IsEnabled = false;
        InlineCreatePanel.Visibility = Visibility.Collapsed;
        MenuSave.IsEnabled = false;
        UpdateExplorerEmptyState();
        UpdateEditorStatus(null);
        UpdateWelcomeVisibility();
        UpdateAiEmptyState();
        AiUsageText.Text = "Ready";

        _aiSettings = _aiSettings with { LastWorkspacePath = string.Empty };
        if (_aiStorageReady)
        {
            await PersistPreferencesSilentlyAsync();
        }
        SetStatus("Closed folder.");
    }

    private static string[] BuildUpdatedRecentWorkspaces(IReadOnlyList<string>? existing, string folderPath)
    {
        var list = new List<string>(8) { folderPath };
        if (existing is not null)
        {
            foreach (var item in existing)
            {
                if (!string.IsNullOrWhiteSpace(item) &&
                    !string.Equals(item, folderPath, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(item);
                    if (list.Count >= 8)
                    {
                        break;
                    }
                }
            }
        }
        return [.. list];
    }

    private async Task RemoveStaleRecentWorkspaceAsync(string missingPath)
    {
        var existing = _aiSettings.RecentWorkspaces;
        var filtered = existing is null
            ? []
            : existing
                .Where(p => !string.Equals(p, missingPath, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        var updatedLast = string.Equals(_aiSettings.LastWorkspacePath, missingPath, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : _aiSettings.LastWorkspacePath;

        _aiSettings = _aiSettings with
        {
            LastWorkspacePath = updatedLast,
            RecentWorkspaces = filtered
        };
        UpdateRecentWorkspacesUi();
        if (_aiStorageReady)
        {
            await PersistPreferencesSilentlyAsync();
        }
    }

    private void UpdateRecentWorkspacesUi()
    {
        var recents = (_aiSettings.RecentWorkspaces ?? [])
            .Where(Directory.Exists)
            .ToArray();

        // Populate WelcomePage Recent list (preserve WelcomeNoRecentText)
        for (var i = WelcomeRecentList.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(WelcomeRecentList.Children[i], WelcomeNoRecentText))
            {
                WelcomeRecentList.Children.RemoveAt(i);
            }
        }

        if (recents.Length == 0)
        {
            WelcomeNoRecentText.Visibility = Visibility.Visible;
        }
        else
        {
            WelcomeNoRecentText.Visibility = Visibility.Collapsed;
            foreach (var path in recents.Take(6))
            {
                var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(name))
                {
                    name = path;
                }
                var labelPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                labelPanel.Children.Add(new TextBlock
                {
                    Text = name,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 55, 148, 255))
                });
                labelPanel.Children.Add(new TextBlock
                {
                    Text = path,
                    FontSize = 11,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 134, 134, 134)),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var link = new HyperlinkButton
                {
                    Padding = new Thickness(0),
                    Content = labelPanel
                };
                var capturedPath = path;
                link.Click += async (_, _) => await OpenWorkspaceFolderAsync(capturedPath);
                WelcomeRecentList.Children.Add(link);
            }
        }

        // Populate File -> Open Recent menu
        MenuOpenRecent.Items.Clear();
        if (recents.Length == 0)
        {
            MenuOpenRecent.Items.Add(new MenuFlyoutItem { Text = "No recent items", IsEnabled = false });
        }
        else
        {
            foreach (var path in recents)
            {
                var item = new MenuFlyoutItem { Text = path };
                var capturedPath = path;
                item.Click += async (_, _) => await OpenWorkspaceFolderAsync(capturedPath);
                MenuOpenRecent.Items.Add(item);
            }
            MenuOpenRecent.Items.Add(new MenuFlyoutSeparator());
            var clearItem = new MenuFlyoutItem { Text = "Clear Recently Opened" };
            clearItem.Click += async (_, _) =>
            {
                _aiSettings = _aiSettings with { RecentWorkspaces = [] };
                UpdateRecentWorkspacesUi();
                if (_aiStorageReady)
                {
                    await PersistPreferencesSilentlyAsync();
                }
            };
            MenuOpenRecent.Items.Add(clearItem);
        }
        MenuOpenRecent.Items.Add(new MenuFlyoutSeparator());
        var moreItem = new MenuFlyoutItem { Text = "More...", Tag = "file.openRecent" };
        moreItem.Click += MenuCommand_Click;
        MenuOpenRecent.Items.Add(moreItem);
    }

    private void NewFileButton_Click(object sender, RoutedEventArgs e)
    {
        BeginInlineExplorerCreate(isDirectory: false);
    }

    private void BeginInlineExplorerCreate(bool isDirectory)
    {
        var workspacePath = _workspacePath;
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            SetStatus("Open a folder before creating files or folders.");
            return;
        }

        ShowSideBarView("explorer");

        var targetDir = workspacePath;
        if (FileList.SelectedItem is ExplorerEntry selected)
        {
            if (selected.IsDirectory)
            {
                targetDir = selected.Path;
                if (!selected.IsExpanded)
                {
                    selected.IsExpanded = true;
                    if (selected.Children is null)
                    {
                        try
                        {
                            selected.Children = ReadDirectoryEntries(selected.Path, selected.Depth + 1);
                        }
                        catch
                        {
                            selected.IsExpanded = false;
                        }
                    }
                    RefreshVisibleEntries();
                }
            }
            else
            {
                targetDir = Path.GetDirectoryName(selected.Path) ?? workspacePath;
            }
        }

        _inlineCreateIsDirectory = isDirectory;
        _inlineCreateTargetDir = targetDir;

        var relParent = Path.GetRelativePath(workspacePath, targetDir).Replace('\\', '/');
        var parentDisplay = relParent == "." ? "/" : $"/{relParent}/";
        InlineCreateParentText.Text = isDirectory
            ? $"New folder in {parentDisplay}"
            : $"New file in {parentDisplay}";
        InlineCreateBox.PlaceholderText = isDirectory
            ? "folder-name (Enter to create, Esc to cancel)"
            : "filename.ext or sub/file.ext (Enter to create)";

        InlineCreateErrorBorder.Visibility = Visibility.Collapsed;
        InlineCreateErrorText.Text = string.Empty;
        InlineCreateBox.Text = string.Empty;
        UpdateInlineCreateBadge(string.Empty);
        InlineCreatePanel.Visibility = Visibility.Visible;

        DispatcherQueue.TryEnqueue(() =>
        {
            InlineCreateBox.Focus(FocusState.Programmatic);
        });
    }

    private void UpdateInlineCreateBadge(string input)
    {
        if (_inlineCreateIsDirectory)
        {
            InlineCreateBadge.Text = "DIR";
            InlineCreateBadge.Foreground = FileLanguageCatalog.Folder.IconBrush;
            return;
        }

        var trimmed = input.Trim();
        var fileName = Path.GetFileName(trimmed.Replace('/', Path.DirectorySeparatorChar));
        var language = FileLanguageCatalog.Detect(fileName);
        InlineCreateBadge.Text = language.Badge;
        InlineCreateBadge.Foreground = language.IconBrush;
    }

    private void InlineCreateBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateInlineCreateBadge(InlineCreateBox.Text);
        if (InlineCreateErrorBorder.Visibility == Visibility.Visible &&
            !string.IsNullOrWhiteSpace(_workspacePath) &&
            !string.IsNullOrWhiteSpace(_inlineCreateTargetDir))
        {
            if (TryValidateInlineRelativePath(
                    InlineCreateBox.Text,
                    _inlineCreateTargetDir,
                    _workspacePath,
                    _inlineCreateIsDirectory,
                    out _,
                    out var error))
            {
                InlineCreateErrorBorder.Visibility = Visibility.Collapsed;
                InlineCreateErrorText.Text = string.Empty;
            }
            else
            {
                InlineCreateErrorText.Text = error;
            }
        }
    }

    private async void InlineCreateBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await CommitInlineExplorerCreateAsync();
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            HideInlineCreatePanel();
        }
    }

    private void InlineCreateBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_inlineCreateCommitting && string.IsNullOrWhiteSpace(InlineCreateBox.Text))
        {
            HideInlineCreatePanel();
        }
    }

    private void HideInlineCreatePanel()
    {
        InlineCreatePanel.Visibility = Visibility.Collapsed;
        InlineCreateErrorBorder.Visibility = Visibility.Collapsed;
        InlineCreateErrorText.Text = string.Empty;
        InlineCreateBox.Text = string.Empty;
    }

    private async Task CommitInlineExplorerCreateAsync()
    {
        if (_inlineCreateCommitting ||
            string.IsNullOrWhiteSpace(_workspacePath) ||
            string.IsNullOrWhiteSpace(_inlineCreateTargetDir))
        {
            return;
        }

        if (!TryValidateInlineRelativePath(
                InlineCreateBox.Text,
                _inlineCreateTargetDir,
                _workspacePath,
                _inlineCreateIsDirectory,
                out var resolvedFullPath,
                out var error))
        {
            InlineCreateErrorText.Text = error;
            InlineCreateErrorBorder.Visibility = Visibility.Visible;
            InlineCreateBox.Focus(FocusState.Programmatic);
            return;
        }

        _inlineCreateCommitting = true;
        try
        {
            if (_inlineCreateIsDirectory)
            {
                Directory.CreateDirectory(resolvedFullPath);
            }
            else
            {
                var parent = Path.GetDirectoryName(resolvedFullPath)!;
                Directory.CreateDirectory(parent);
                using (File.Create(resolvedFullPath))
                {
                }
            }

            HideInlineCreatePanel();
            _aiAgent.InvalidateWorkspaceIndex();
            ExpandAncestorsInTree(_workspacePath, resolvedFullPath);
            RefreshWorkspaceTree();

            var createdEntry = _visibleEntries.FirstOrDefault(entry =>
                string.Equals(entry.Path, resolvedFullPath, StringComparison.OrdinalIgnoreCase));
            if (createdEntry is not null)
            {
                FileList.SelectedItem = createdEntry;
            }

            if (_inlineCreateIsDirectory)
            {
                SetStatus($"Created folder {Path.GetRelativePath(_workspacePath, resolvedFullPath).Replace('\\', '/')}");
            }
            else
            {
                await OpenFileAsync(resolvedFullPath);
            }
        }
        catch (Exception exception)
        {
            InlineCreateErrorText.Text = $"Could not create: {exception.Message}";
            InlineCreateErrorBorder.Visibility = Visibility.Visible;
        }
        finally
        {
            _inlineCreateCommitting = false;
        }
    }

    private void ExpandAncestorsInTree(string workspaceRoot, string targetFullPath)
    {
        var relative = Path.GetRelativePath(workspaceRoot, targetFullPath);
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1)
        {
            return;
        }

        var currentList = _rootEntries;
        var currentPath = workspaceRoot;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            currentPath = Path.Combine(currentPath, parts[i]);
            var match = currentList.FirstOrDefault(e =>
                e.IsDirectory && string.Equals(e.Path, currentPath, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                break;
            }
            match.IsExpanded = true;
            match.Children ??= ReadDirectoryEntries(match.Path, match.Depth + 1);
            currentList = match.Children;
        }
        RefreshVisibleEntries();
    }

    public static bool TryValidateInlineRelativePath(
        string rawInput,
        string targetDir,
        string workspaceRoot,
        bool isDirectory,
        out string resolvedFullPath,
        out string error)
    {
        return WorkspaceTools.TryValidateInlineRelativePath(
            rawInput,
            targetDir,
            workspaceRoot,
            isDirectory,
            out resolvedFullPath,
            out error);
    }

    private static int CompareExplorerEntries(ExplorerEntry left, ExplorerEntry right)
    {
        var directoryOrder = right.IsDirectory.CompareTo(left.IsDirectory);
        return directoryOrder != 0
            ? directoryOrder
            : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
    }

    private async void FileList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ExplorerEntry entry)
        {
            return;
        }

        if (entry.IsDirectory)
        {
            entry.IsExpanded = !entry.IsExpanded;
            if (entry.IsExpanded && entry.Children is null)
            {
                try
                {
                    entry.Children = ReadDirectoryEntries(entry.Path, entry.Depth + 1);
                }
                catch (Exception exception)
                {
                    entry.IsExpanded = false;
                    SetStatus($"Could not read folder: {exception.Message}");
                }
            }

            RefreshVisibleEntries();
            return;
        }

        await OpenFileAsync(entry.Path);
    }

    private async Task OpenFileAsync(string path)
    {
        var existingTab = _tabs.FirstOrDefault(tab =>
            string.Equals(tab.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existingTab is not null)
        {
            TabList.SelectedItem = existingTab;
            return;
        }

        try
        {
            var content = await File.ReadAllTextAsync(path);
            var tab = new EditorTab(path, Path.GetFileName(path), content);
            _tabs.Add(tab);
            TabList.SelectedItem = tab;
            SetStatus($"Opened {tab.Name}");
        }
        catch (Exception exception)
        {
            SetStatus($"Could not open file: {exception.Message}");
        }
    }

    private void TabList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        MenuSave.IsEnabled = _editorReady && TabList.SelectedItem is EditorTab;
        if (TabList.SelectedItem is not EditorTab tab)
        {
            UpdateEditorStatus(null);
            UpdateWelcomeVisibility();
            return;
        }
        if (!_editorReady)
        {
            return;
        }

        ShowTabInEditor(tab);
    }

    private void ShowTabInEditor(EditorTab tab)
    {
        _forceWelcome = false;
        MenuSave.IsEnabled = true;
        UpdateWelcomeVisibility();
        UpdateEditorStatus(tab);
        PostEditorMessage(new
        {
            type = "open",
            path = tab.Path,
            name = tab.Name,
            language = FileLanguageCatalog.Detect(tab.Name).MonacoLanguage,
            content = tab.Content
        });
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_editorReady)
        {
            return;
        }

        try
        {
            await EditorWebView.CoreWebView2.ExecuteScriptAsync("window.aiideSave()");
        }
        catch (Exception exception)
        {
            SetStatus($"Could not save file: {exception.Message}");
        }
    }

    private async void CoreWebView2_WebMessageReceived(
        object? sender,
        CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            var root = message.RootElement;
            var type = root.GetProperty("type").GetString();

            if (type == "ready")
            {
                _editorReady = true;
                EditorFallback.Visibility = Visibility.Collapsed;
                if (TabList.SelectedItem is EditorTab selectedTab)
                {
                    ShowTabInEditor(selectedTab);
                }
                return;
            }

            if (type == "changed")
            {
                var path = root.GetProperty("path").GetString();
                var tab = _tabs.FirstOrDefault(candidate =>
                    string.Equals(candidate.Path, path, StringComparison.OrdinalIgnoreCase));
                if (tab is not null)
                {
                    tab.IsDirty = true;
                }
                return;
            }

            if (type == "save")
            {
                await SaveEditorContentAsync(
                    root.GetProperty("path").GetString(),
                    root.GetProperty("content").GetString());
                return;
            }

            if (type == "cursor")
            {
                var line = root.GetProperty("line").GetInt32();
                var column = root.GetProperty("column").GetInt32();
                var selected = root.TryGetProperty("selected", out var selectedEl) ? selectedEl.GetInt32() : 0;
                CursorStatusText.Text = selected > 0
                    ? $"Ln {line}, Col {column} ({selected} selected)"
                    : $"Ln {line}, Col {column}";
                return;
            }

            if (type == "shortcut")
            {
                ExecuteShellCommand(root.GetProperty("id").GetString());
            }
        }
        catch (Exception exception)
        {
            SetStatus($"Editor message failed: {exception.Message}");
        }
    }

    private async Task SaveEditorContentAsync(string? path, string? content)
    {
        if (string.IsNullOrWhiteSpace(path) || content is null || string.IsNullOrWhiteSpace(_workspacePath))
        {
            SetStatus("Cannot save: no workspace or file is open.");
            return;
        }

        try
        {
            var workspace = Path.GetFullPath(_workspacePath);
            var fullPath = Path.GetFullPath(path);
            var workspacePrefix = workspace.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase))
            {
                SetStatus("Save blocked: the file is outside the open workspace.");
                return;
            }

            await File.WriteAllTextAsync(fullPath, content);
            var tab = _tabs.FirstOrDefault(candidate =>
                string.Equals(candidate.Path, fullPath, StringComparison.OrdinalIgnoreCase));
            if (tab is not null)
            {
                tab.Content = content;
                tab.IsDirty = false;
            }
            _aiAgent.InvalidateWorkspaceIndex();
            SetStatus($"Saved {Path.GetFileName(fullPath)}");
        }
        catch (Exception exception)
        {
            SetStatus($"Could not save file: {exception.Message}");
        }
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
        var entry = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        var combined = OutputLog.Text + entry;
        if (combined.Length > 20_000)
        {
            combined = combined[^15_000..];
        }
        OutputLog.Text = combined;
    }

    private void PostEditorMessage<T>(T message)
    {
        EditorWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private static List<ExplorerEntry> ReadDirectoryEntries(string directoryPath, int depth)
    {
        var entries = new List<ExplorerEntry>();
        entries.AddRange(Directory.EnumerateDirectories(directoryPath)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(path => new ExplorerEntry(path, Path.GetFileName(path), true, depth)));
        entries.AddRange(Directory.EnumerateFiles(directoryPath)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(path => new ExplorerEntry(path, Path.GetFileName(path), false, depth)));
        return entries;
    }

    private void RefreshVisibleEntries()
    {
        _visibleEntries.Clear();
        if (string.IsNullOrWhiteSpace(_workspacePath))
        {
            return;
        }

        foreach (var entry in _rootEntries)
        {
            AddVisibleEntry(entry);
        }
    }

    private void RefreshWorkspaceTree()
    {
        if (string.IsNullOrWhiteSpace(_workspacePath))
        {
            return;
        }

        var expandedPaths = _visibleEntries
            .Where(entry => entry.IsDirectory && entry.IsExpanded)
            .Select(entry => entry.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var refreshedRoot = ReadDirectoryEntries(_workspacePath, 0);
        foreach (var entry in refreshedRoot)
        {
            RestoreExpandedDirectories(entry, expandedPaths);
        }

        _rootEntries.Clear();
        _rootEntries.AddRange(refreshedRoot);
        RefreshVisibleEntries();
    }

    private static void RestoreExpandedDirectories(
        ExplorerEntry entry,
        IReadOnlySet<string> expandedPaths)
    {
        if (!entry.IsDirectory || !expandedPaths.Contains(entry.Path))
        {
            return;
        }

        entry.IsExpanded = true;
        entry.Children = ReadDirectoryEntries(entry.Path, entry.Depth + 1);
        foreach (var child in entry.Children)
        {
            RestoreExpandedDirectories(child, expandedPaths);
        }
    }

    private void AddVisibleEntry(ExplorerEntry entry)
    {
        _visibleEntries.Add(entry);
        if (!entry.IsExpanded || entry.Children is null)
        {
            return;
        }

        foreach (var child in entry.Children)
        {
            AddVisibleEntry(child);
        }
    }
}
