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
    private readonly AiCodingAgent _aiAgent;
    private readonly Task _aiInitialization;
    private string? _workspacePath;
    private string? _conversationId;
    private string _projectMemory = string.Empty;
    private bool _aiStorageReady;
    private bool _aiBusy;
    private bool _editorReady;
    private bool _commandRunning;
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
        InitializeEditor();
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

            await EditorWebView.EnsureCoreWebView2Async();
            EditorWebView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
            EditorWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "aiide.local",
                assetsPath,
                CoreWebView2HostResourceAccessKind.Allow);
            EditorWebView.CoreWebView2.Navigate("https://aiide.local/editor.html");
        }
        catch (Exception exception)
        {
            EditorFallback.Text = "The editor could not start. Check that the WebView2 Runtime is installed.";
            SetStatus($"Editor initialization failed: {exception.Message}");
        }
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

        if (string.Equals(_workspacePath, folder.Path, StringComparison.OrdinalIgnoreCase))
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
                Content = "Opening another folder will close dirty editor tabs and discard any pending AI edit.",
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
                    return;
                }
            }
            _aiAgent.DiscardPendingEdit(pendingEdit);
        }

        _workspacePath = folder.Path;
        WorkspaceLabel.Text = folder.Name;
        NewFileButton.IsEnabled = true;
        _tabs.Clear();
        _rootEntries.Clear();
        _visibleEntries.Clear();

        try
        {
            _rootEntries.AddRange(ReadDirectoryEntries(_workspacePath, 0));
            RefreshVisibleEntries();

            SetStatus($"Opened {_workspacePath}");
            TerminalOutput.Text = $"Workspace: {_workspacePath}{Environment.NewLine}";
            await LoadProjectAiAsync(_workspacePath);
        }
        catch (Exception exception)
        {
            SetStatus($"Could not read folder: {exception.Message}");
        }
    }

    private async void NewFileButton_Click(object sender, RoutedEventArgs e)
    {
        var workspacePath = _workspacePath;
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            SetStatus("Open a folder before creating a file.");
            return;
        }

        var fileNameBox = new TextBox { PlaceholderText = "Example: Main.java" };
        var iconPreview = new TextBlock
        {
            FontSize = 20,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var languagePreview = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 190, 190, 190))
        };
        var validationMessage = new TextBlock
        {
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 244, 135, 113)),
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = new ContentDialog
        {
            Title = "New File",
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = RootGrid.XamlRoot,
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "Enter a file name. The language and icon update from its extension." },
                    fileNameBox,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children = { iconPreview, languagePreview }
                    },
                    validationMessage
                }
            }
        };

        void UpdatePreview()
        {
            var fileName = fileNameBox.Text.Trim();
            var language = FileLanguageCatalog.Detect(fileName);
            iconPreview.Text = language.Badge;
            iconPreview.Foreground = language.IconBrush;
            languagePreview.Text = language.Name;
            dialog.IsPrimaryButtonEnabled =
                TryValidateNewFileName(fileName, workspacePath, out var error);
            validationMessage.Text = error;
        }

        fileNameBox.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var name = fileNameBox.Text.Trim();
        var path = Path.Combine(workspacePath, name);
        try
        {
            using (File.Create(path))
            {
            }

            _rootEntries.Add(new ExplorerEntry(path, name, false, 0));
            _rootEntries.Sort(CompareExplorerEntries);
            RefreshVisibleEntries();
            _aiAgent.InvalidateWorkspaceIndex();
            await OpenFileAsync(path);
        }
        catch (Exception exception)
        {
            SetStatus($"Could not create file: {exception.Message}");
        }
    }

    private static bool TryValidateNewFileName(string name, string? workspacePath, out string error)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Enter a file name.";
            return false;
        }

        if (name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith(' ') ||
            name.EndsWith('.'))
        {
            error = "Use a valid file name without folder paths.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            error = "Open a folder first.";
            return false;
        }

        var path = Path.Combine(workspacePath, name);
        if (File.Exists(path) || Directory.Exists(path))
        {
            error = "A file or folder with that name already exists.";
            return false;
        }

        error = string.Empty;
        return true;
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
        SaveButton.IsEnabled = _editorReady && TabList.SelectedItem is EditorTab;
        if (!_editorReady || TabList.SelectedItem is not EditorTab tab)
        {
            return;
        }

        ShowTabInEditor(tab);
    }

    private void ShowTabInEditor(EditorTab tab)
    {
        SaveButton.IsEnabled = true;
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

    private async void RunCommandButton_Click(object sender, RoutedEventArgs e)
    {
        await RunTerminalCommandAsync();
    }

    private async void TerminalCommand_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await RunTerminalCommandAsync();
        }
    }

    private async Task RunTerminalCommandAsync()
    {
        var command = TerminalCommand.Text.Trim();
        if (command.Length == 0 || _commandRunning)
        {
            return;
        }

        var workingDirectory = _workspacePath ?? Environment.CurrentDirectory;
        TerminalCommand.Text = string.Empty;
        AppendTerminalText($"PS {workingDirectory}> {command}{Environment.NewLine}");
        _commandRunning = true;
        RunCommandButton.IsEnabled = false;
        TerminalState.Text = "PowerShell Â· running";

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            },
            EnableRaisingEvents = true
        };
        process.StartInfo.ArgumentList.Add("-NoLogo");
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-Command");
        process.StartInfo.ArgumentList.Add(command);
        var capturedOutput = new System.Text.StringBuilder();
        void AppendCapturedOutput(string line)
        {
            lock (capturedOutput)
            {
                if (capturedOutput.Length < 4000)
                {
                    capturedOutput.AppendLine(line);
                }
            }
        }
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                AppendCapturedOutput(args.Data);
                DispatcherQueue.TryEnqueue(() => AppendTerminalText(args.Data + Environment.NewLine));
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                AppendCapturedOutput(args.Data);
                DispatcherQueue.TryEnqueue(() => AppendTerminalText(args.Data + Environment.NewLine));
            }
        };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync();
            AppendTerminalText($"[exit code {process.ExitCode}]{Environment.NewLine}");
            SetStatus($"Command finished with exit code {process.ExitCode}");
            if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(_workspacePath))
            {
                string outputTail;
                lock (capturedOutput)
                {
                    var raw = capturedOutput.ToString().Trim();
                    outputTail = raw.Length > 600 ? raw[^600..] : raw;
                }
                await RecordEpisodicTraceAsync(
                    _workspacePath,
                    "command_failure",
                    $"PowerShell command failed (exit {process.ExitCode}): {command}",
                    whatFailed: string.IsNullOrWhiteSpace(outputTail) ? $"Exit code {process.ExitCode}" : outputTail,
                    whatFixedIt: null,
                    relatedFiles: []);
            }
        }
        catch (Exception exception)
        {
            AppendTerminalText($"[command failed: {exception.Message}]{Environment.NewLine}");
            SetStatus($"Command failed: {exception.Message}");
        }
        finally
        {
            _commandRunning = false;
            RunCommandButton.IsEnabled = true;
            TerminalState.Text = "PowerShell Â· command runner";
        }
    }

    private void AppendTerminalText(string text)
    {
        TerminalOutput.Text += text;
        TerminalOutput.SelectionStart = TerminalOutput.Text.Length;
        TerminalOutput.SelectionLength = 0;
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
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
