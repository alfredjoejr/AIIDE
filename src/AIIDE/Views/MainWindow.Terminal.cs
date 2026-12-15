using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.UI;

namespace AIIDE.Views;

public sealed class TerminalSessionItem(string id, string title, string iconGlyph)
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string IconGlyph { get; } = iconGlyph;
}

public sealed partial class MainWindow : Window
{
    private readonly ObservableCollection<TerminalSessionItem> _terminalSessions = [];
    private readonly Dictionary<string, ConPtyTerminalSession> _terminalMap = new(StringComparer.Ordinal);
    private bool _terminalWebReady;
    private string? _activeTerminalId;
    private string? _pendingTerminalDirectory;
    private TerminalProfile _defaultTerminalProfile = TerminalProfile.GetDefault();
    private int _terminalCounter;

    public ObservableCollection<TerminalSessionItem> TerminalSessions => _terminalSessions;

    private async void InitializeTerminal()
    {
        PopulateTerminalProfiles();
        Closed += (_, _) => DisposeAllTerminals();

        try
        {
            var assetsPath = Path.Combine(AppContext.BaseDirectory, "WebAssets");
            if (!File.Exists(Path.Combine(assetsPath, "terminal.html")) ||
                !File.Exists(Path.Combine(assetsPath, "xterm", "xterm.js")))
            {
                TerminalFallback.Text = "Terminal assets are missing. Run npm run copy:monaco.";
                return;
            }

            await _webViewInitLock.WaitAsync();
            try
            {
                await TerminalWebView.EnsureCoreWebView2Async();
            }
            finally
            {
                _webViewInitLock.Release();
            }
            TerminalWebView.DefaultBackgroundColor = Color.FromArgb(255, 24, 24, 24);
            TerminalWebView.CoreWebView2.WebMessageReceived += TerminalWebView_WebMessageReceived;
            TerminalWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "aiide.local",
                assetsPath,
                CoreWebView2HostResourceAccessKind.Allow);
            TerminalWebView.CoreWebView2.Navigate("https://aiide.local/terminal.html");
        }
        catch (Exception exception)
        {
            TerminalFallback.Text = $"Terminal could not start: {FirstMessageLine(exception.Message)}";
        }
    }

    private void PopulateTerminalProfiles()
    {
        TerminalProfileFlyout.Items.Clear();
        var profiles = TerminalProfile.DiscoverAvailable();
        _defaultTerminalProfile = profiles[0];
        TerminalState.Text = _defaultTerminalProfile.ShortName;

        foreach (var profile in profiles)
        {
            var item = new MenuFlyoutItem { Text = profile.DisplayName };
            var captured = profile;
            item.Click += (_, _) =>
            {
                _defaultTerminalProfile = captured;
                ShowPanelTab("terminal");
                CreateTerminalSession(captured);
            };
            TerminalProfileFlyout.Items.Add(item);
        }
    }

    private void TerminalWebView_WebMessageReceived(
        object? sender,
        CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.GetProperty("type").GetString();

            switch (type)
            {
                case "ready":
                {
                    _terminalWebReady = true;
                    TerminalFallback.Visibility = Visibility.Collapsed;
                    if (_terminalSessions.Count == 0)
                    {
                        var initialDir = _pendingTerminalDirectory ?? _workspacePath ?? Environment.CurrentDirectory;
                        _pendingTerminalDirectory = null;
                        CreateTerminalSession(_defaultTerminalProfile, initialDir);
                    }
                    break;
                }
                case "input":
                {
                    var id = root.GetProperty("id").GetString();
                    var data = root.GetProperty("data").GetString();
                    if (id is not null && data is not null && _terminalMap.TryGetValue(id, out var session))
                    {
                        session.Write(data);
                    }
                    break;
                }
                case "resize":
                {
                    var id = root.GetProperty("id").GetString();
                    var cols = root.GetProperty("cols").GetInt32();
                    var rows = root.GetProperty("rows").GetInt32();
                    if (id is not null && _terminalMap.TryGetValue(id, out var session))
                    {
                        session.Resize((short)Math.Clamp(cols, 2, 1000), (short)Math.Clamp(rows, 2, 1000));
                    }
                    break;
                }
                case "shortcut":
                {
                    ExecuteShellCommand(root.GetProperty("id").GetString());
                    break;
                }
            }
        }
        catch (Exception exception)
        {
            SetStatus($"Terminal message failed: {exception.Message}");
        }
    }

    private void CreateTerminalSession(TerminalProfile? profile = null, string? workingDirectory = null)
    {
        profile ??= _defaultTerminalProfile;
        workingDirectory ??= _workspacePath ?? Environment.CurrentDirectory;

        if (!_terminalWebReady)
        {
            _pendingTerminalDirectory = workingDirectory;
            return;
        }

        var id = $"term-{++_terminalCounter}";
        ConPtyTerminalSession session;
        try
        {
            session = new ConPtyTerminalSession(id, profile, workingDirectory);
        }
        catch (Exception exception)
        {
            SetStatus($"Could not start {profile.DisplayName}: {exception.Message}");
            return;
        }

        session.OutputReceived += chunk =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_terminalWebReady && _terminalMap.ContainsKey(id))
                {
                    PostTerminalMessage(new { type = "output", id, data = chunk });
                }
            });
        };

        session.Exited += exitCode =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_terminalWebReady && _terminalMap.ContainsKey(id))
                {
                    PostTerminalMessage(new
                    {
                        type = "output",
                        id,
                        data = $"\r\n\x1B[90m[Process exited with code {exitCode}]\x1B[0m\r\n"
                    });
                }
                if (exitCode != 0 && !string.IsNullOrWhiteSpace(_workspacePath))
                {
                    _ = RecordEpisodicTraceAsync(
                        _workspacePath,
                        "command_failure",
                        $"Terminal '{profile.ShortName}' exited with code {exitCode}",
                        whatFailed: $"Exit code {exitCode}",
                        whatFixedIt: null,
                        relatedFiles: []);
                }
            });
        };

        _terminalMap[id] = session;
        var item = new TerminalSessionItem(id, profile.ShortName, "\uE756");
        _terminalSessions.Add(item);

        PostTerminalMessage(new { type = "create", id });
        TerminalSessionList.SelectedItem = item;
        _activeTerminalId = id;
        TerminalState.Text = profile.ShortName;
    }

    private void TerminalSessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TerminalSessionList.SelectedItem is TerminalSessionItem item)
        {
            ActivateTerminalSession(item.Id);
        }
    }

    private void ActivateTerminalSession(string id)
    {
        if (!_terminalMap.TryGetValue(id, out var session))
        {
            return;
        }

        _activeTerminalId = id;
        TerminalState.Text = session.Title;
        if (_terminalWebReady)
        {
            PostTerminalMessage(new { type = "activate", id });
        }
    }

    private void KillTerminalItemButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string id)
        {
            KillTerminalSession(id);
        }
    }

    private void KillActiveTerminal()
    {
        if (_activeTerminalId is not null)
        {
            KillTerminalSession(_activeTerminalId);
        }
    }

    private void KillTerminalSession(string id)
    {
        if (_terminalMap.Remove(id, out var session))
        {
            session.Dispose();
        }

        var item = _terminalSessions.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        var index = item is not null ? _terminalSessions.IndexOf(item) : -1;
        if (item is not null)
        {
            _terminalSessions.Remove(item);
        }

        if (_terminalWebReady)
        {
            PostTerminalMessage(new { type = "dispose", id });
        }

        if (_terminalSessions.Count > 0)
        {
            var next = _terminalSessions[Math.Clamp(index, 0, _terminalSessions.Count - 1)];
            TerminalSessionList.SelectedItem = next;
            ActivateTerminalSession(next.Id);
        }
        else
        {
            _activeTerminalId = null;
            TerminalState.Text = _defaultTerminalProfile.ShortName;
        }
    }

    private void ClearActiveTerminal()
    {
        if (_terminalWebReady && _activeTerminalId is not null)
        {
            PostTerminalMessage(new { type = "clear", id = _activeTerminalId });
        }
    }

    private void FocusActiveTerminal()
    {
        if (!_terminalWebReady)
        {
            return;
        }
        if (_terminalSessions.Count == 0)
        {
            CreateTerminalSession(_defaultTerminalProfile);
            return;
        }
        if (_activeTerminalId is not null)
        {
            PostTerminalMessage(new { type = "focus", id = _activeTerminalId });
        }
    }

    private string? GetActiveTerminalRecentText(int maxChars = 4000)
    {
        if (_activeTerminalId is not null &&
            _terminalMap.TryGetValue(_activeTerminalId, out var session))
        {
            var text = session.GetRecentPlainText(maxChars);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        return null;
    }

    private void PostTerminalMessage<T>(T message)
    {
        TerminalWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private void DisposeAllTerminals()
    {
        foreach (var session in _terminalMap.Values)
        {
            session.Dispose();
        }
        _terminalMap.Clear();
    }
}
