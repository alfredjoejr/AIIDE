using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace AIIDE.Views;

public sealed partial class MainWindow : Window
{
    private string _activeSideView = "explorer";
    private bool _sideBarVisible = true;
    private double _savedSideBarWidth = 260;

    private string _activePanelTab = "terminal";
    private bool _panelVisible = true;
    private GridLength _savedPanelHeight = new(240);
    private bool _panelMaximized;

    private bool _agentVisible;
    private double _savedAgentWidth = 340;

    private bool _wordWrap;
    private bool _minimap = true;
    private bool _statusBarVisible = true;
    private bool _forceWelcome;

    private static readonly SolidColorBrush ActiveIconBrush = new(Color.FromArgb(255, 215, 215, 215));
    private static readonly SolidColorBrush InactiveIconBrush = new(Color.FromArgb(255, 134, 134, 134));
    private static readonly SolidColorBrush ActiveTabTextBrush = new(Color.FromArgb(255, 231, 231, 231));
    private static readonly SolidColorBrush InactiveTabTextBrush = new(Color.FromArgb(255, 157, 157, 157));

    private void InitializeShell()
    {
        Title = "AIIDE";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarGrid);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = true;
            presenter.IsMinimizable = true;
            presenter.IsResizable = true;
        }
        FitWindowToDisplayWorkArea();

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var titleBar = AppWindow.TitleBar;
            titleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 204, 204, 204);
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(255, 42, 45, 46);
            titleBar.ButtonHoverForegroundColor = Colors.White;
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 134, 134, 134);
        }

        TitleBarGrid.Loaded += (_, _) => UpdateTitleBarRegions();
        TitleBarGrid.SizeChanged += (_, _) => UpdateTitleBarRegions();
        CommandCenterButton.SizeChanged += (_, _) => UpdateTitleBarRegions();
        LayoutButtonsPanel.SizeChanged += (_, _) => UpdateTitleBarRegions();
        AppWindow.Changed += (_, _) => UpdateTitleBarRegions();

        RegisterKeyboardAccelerators();

        WorkspaceLayout.SizeChanged += (_, _) => ClampWorkspaceColumns();
        WelcomePage.SizeChanged += (_, _) => UpdateWelcomeColumnsLayout();

        SideBarSplitter.DragDelta += delta =>
        {
            var maxSideBar = WorkspaceLayout.ActualWidth > 0
                ? Math.Max(170, WorkspaceLayout.ActualWidth - 48 - (_agentVisible ? AiColumn.ActualWidth + 4 : 0) - 260 - 4)
                : 600;
            _savedSideBarWidth = Math.Clamp(SideBarColumn.ActualWidth + delta, 170, Math.Min(600, maxSideBar));
            SideBarColumn.Width = new GridLength(_savedSideBarWidth);
            ClampWorkspaceColumns();
        };

        PanelSplitter.DragDelta += delta =>
        {
            if (_panelMaximized)
            {
                _panelMaximized = false;
                EditorRow.Height = new GridLength(1, GridUnitType.Star);
            }
            var maxHeight = Math.Max(120, EditorPanelGrid.ActualHeight - 150);
            var next = Math.Clamp(PanelRow.ActualHeight - delta, 100, maxHeight);
            _savedPanelHeight = new GridLength(next);
            PanelRow.Height = _savedPanelHeight;
        };

        AiSplitter.DragDelta += delta =>
        {
            var maxAgent = WorkspaceLayout.ActualWidth > 0
                ? Math.Max(250, WorkspaceLayout.ActualWidth - 48 - (_sideBarVisible ? SideBarColumn.ActualWidth + 4 : 0) - 260 - 4)
                : 720;
            _savedAgentWidth = Math.Clamp(AiColumn.ActualWidth - delta, 250, Math.Min(720, maxAgent));
            AiColumn.Width = new GridLength(_savedAgentWidth);
            ClampWorkspaceColumns();
        };

        _tabs.CollectionChanged += (_, _) => UpdateWelcomeVisibility();

        ShowSideBarView("explorer");
        ShowPanelTab("terminal");
        UpdateWelcomeVisibility();
        UpdateExplorerEmptyState();
    }

    private void UpdateTitleBarRegions()
    {
        if (TitleBarGrid.XamlRoot is null || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var scale = TitleBarGrid.XamlRoot.RasterizationScale;
        if (scale <= 0)
        {
            return;
        }

        CaptionSpacer.Width = AppWindow.TitleBar.RightInset / scale;
        var maxRightPx = Math.Max(0, AppWindow.ClientSize.Width - AppWindow.TitleBar.RightInset);

        var rects = new List<RectInt32>(3);
        void AddClippedRect(FrameworkElement element)
        {
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
            {
                return;
            }
            var bounds = element.TransformToVisual(null)
                .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            var x = (int)Math.Round(bounds.X * scale);
            var y = (int)Math.Round(bounds.Y * scale);
            var x2 = Math.Min((int)Math.Round((bounds.X + bounds.Width) * scale), maxRightPx);
            var h = (int)Math.Round(bounds.Height * scale);
            var w = x2 - x;
            if (w > 0 && h > 0)
            {
                rects.Add(new RectInt32(x, y, w, h));
            }
        }

        AddClippedRect(MainMenuBar);
        AddClippedRect(CommandCenterButton);
        AddClippedRect(LayoutButtonsPanel);
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
    }

    private void RegisterKeyboardAccelerators()
    {
        (VirtualKeyModifiers Modifiers, VirtualKey Key, string CommandId)[] shortcuts =
        [
            (VirtualKeyModifiers.Control, VirtualKey.N, "file.newFile"),
            (VirtualKeyModifiers.Control, VirtualKey.O, "file.openFile"),
            (VirtualKeyModifiers.Control, VirtualKey.S, "file.save"),
            (VirtualKeyModifiers.Control, VirtualKey.W, "file.closeEditor"),
            (VirtualKeyModifiers.Control, VirtualKey.B, "view.toggleSidebar"),
            (VirtualKeyModifiers.Control, VirtualKey.J, "view.togglePanel"),
            (VirtualKeyModifiers.Control, (VirtualKey)192, "terminal.toggle"),
            (VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu, VirtualKey.B, "view.toggleAgent"),
            (VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu, VirtualKey.M, "agent.toggleMode"),
            (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.E, "view.explorer"),
            (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.F, "view.search"),
            (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.G, "view.scm"),
            (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.D, "view.run"),
            (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.X, "view.extensions"),
            (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.P, "view.commandPalette"),
            (VirtualKeyModifiers.Control, VirtualKey.G, "go.line")
        ];

        foreach (var (modifiers, key, commandId) in shortcuts)
        {
            var accelerator = new KeyboardAccelerator
            {
                Modifiers = modifiers,
                Key = key
            };
            accelerator.Invoked += (_, args) =>
            {
                args.Handled = true;
                ExecuteShellCommand(commandId);
            };
            RootGrid.KeyboardAccelerators.Add(accelerator);
        }
    }

    private void ActivityButton_Click(object sender, RoutedEventArgs e)
    {
        var view = (sender as FrameworkElement)?.Tag as string;
        if (string.IsNullOrWhiteSpace(view))
        {
            return;
        }

        if (view == "agent")
        {
            ExecuteShellCommand("view.toggleAgent");
            return;
        }

        if (_sideBarVisible && string.Equals(_activeSideView, view, StringComparison.Ordinal))
        {
            SetSideBarVisible(false);
        }
        else
        {
            ShowSideBarView(view);
        }
    }

    private void ShowSideBarView(string view)
    {
        _activeSideView = view;
        SetSideBarVisible(true);

        ExplorerView.Visibility = view == "explorer" ? Visibility.Visible : Visibility.Collapsed;
        SearchView.Visibility = view == "search" ? Visibility.Visible : Visibility.Collapsed;
        ScmView.Visibility = view == "scm" ? Visibility.Visible : Visibility.Collapsed;
        RunView.Visibility = view == "run" ? Visibility.Visible : Visibility.Collapsed;
        RemoteView.Visibility = view == "remote" ? Visibility.Visible : Visibility.Collapsed;
        ExtensionsView.Visibility = view == "extensions" ? Visibility.Visible : Visibility.Collapsed;

        UpdateActivityIndicators();
    }

    private void SetSideBarVisible(bool visible)
    {
        if (!visible && _sideBarVisible && SideBarColumn.ActualWidth > 0)
        {
            _savedSideBarWidth = SideBarColumn.ActualWidth;
        }

        _sideBarVisible = visible;
        SideBarColumn.Width = visible ? new GridLength(_savedSideBarWidth) : new GridLength(0);
        SideBarSplitterColumn.Width = visible ? new GridLength(4) : new GridLength(0);
        SideBarHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SideBarSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        UpdateActivityIndicators();
        ClampWorkspaceColumns();
        if (visible)
        {
            DispatcherQueue.TryEnqueue(() => AiPromptBox.Focus(FocusState.Programmatic));
        }
    }

    private void UpdateActivityIndicators()
    {
        (string Id, Border Indicator, FontIcon Icon)[] items =
        [
            ("explorer", ActivityExplorerIndicator, ActivityExplorerIcon),
            ("search", ActivitySearchIndicator, ActivitySearchIcon),
            ("scm", ActivityScmIndicator, ActivityScmIcon),
            ("run", ActivityRunIndicator, ActivityRunIcon),
            ("remote", ActivityRemoteIndicator, ActivityRemoteIcon),
            ("extensions", ActivityExtensionsIndicator, ActivityExtensionsIcon)
        ];

        foreach (var (id, indicator, icon) in items)
        {
            var isActive = _sideBarVisible && string.Equals(_activeSideView, id, StringComparison.Ordinal);
            indicator.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
            icon.Foreground = isActive ? ActiveIconBrush : InactiveIconBrush;
        }

        ActivityAgentIndicator.Visibility = _agentVisible ? Visibility.Visible : Visibility.Collapsed;
        ActivityAgentIcon.Foreground = _agentVisible ? ActiveIconBrush : InactiveIconBrush;
    }

    private void PanelTab_Click(object sender, RoutedEventArgs e)
    {
        var tab = (sender as FrameworkElement)?.Tag as string;
        if (!string.IsNullOrWhiteSpace(tab))
        {
            ShowPanelTab(tab);
        }
    }

    private void ShowPanelTab(string tab)
    {
        _activePanelTab = tab;
        SetPanelVisible(true);

        TerminalPanel.Visibility = tab == "terminal" ? Visibility.Visible : Visibility.Collapsed;
        ProblemsPanel.Visibility = tab == "problems" ? Visibility.Visible : Visibility.Collapsed;
        OutputPanel.Visibility = tab == "output" ? Visibility.Visible : Visibility.Collapsed;
        DebugPanel.Visibility = tab == "debug" ? Visibility.Visible : Visibility.Collapsed;
        PortsPanel.Visibility = tab == "ports" ? Visibility.Visible : Visibility.Collapsed;

        (string Id, TextBlock Label, Border Underline)[] tabs =
        [
            ("problems", PanelTabProblemsText, PanelTabProblemsUnderline),
            ("output", PanelTabOutputText, PanelTabOutputUnderline),
            ("debug", PanelTabDebugText, PanelTabDebugUnderline),
            ("terminal", PanelTabTerminalText, PanelTabTerminalUnderline),
            ("ports", PanelTabPortsText, PanelTabPortsUnderline)
        ];

        foreach (var (id, label, underline) in tabs)
        {
            var isActive = string.Equals(tab, id, StringComparison.Ordinal);
            label.Foreground = isActive ? ActiveTabTextBrush : InactiveTabTextBrush;
            underline.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SetPanelVisible(bool visible)
    {
        if (!visible && _panelVisible && !_panelMaximized && PanelRow.ActualHeight > 0)
        {
            _savedPanelHeight = new GridLength(PanelRow.ActualHeight);
        }

        _panelVisible = visible;
        if (!visible)
        {
            _panelMaximized = false;
            EditorRow.Height = new GridLength(1, GridUnitType.Star);
            PanelRow.Height = new GridLength(0);
            PanelSplitterRow.Height = new GridLength(0);
        }
        else
        {
            PanelSplitterRow.Height = new GridLength(4);
            PanelRow.Height = _panelMaximized
                ? new GridLength(1, GridUnitType.Star)
                : _savedPanelHeight;
        }

        PanelHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        PanelSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetAgentVisible(bool visible)
    {
        if (!visible && _agentVisible && AiColumn.ActualWidth > 0)
        {
            _savedAgentWidth = AiColumn.ActualWidth;
        }

        _agentVisible = visible;
        AiPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        AiSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        AiColumn.Width = visible ? new GridLength(_savedAgentWidth) : new GridLength(0);
        AiSplitterColumn.Width = visible ? new GridLength(4) : new GridLength(0);

        UpdateActivityIndicators();
        ClampWorkspaceColumns();
        if (_aiStorageReady && _aiSettings.AgentPanelVisible != visible)
        {
            _aiSettings = _aiSettings with { AgentPanelVisible = visible };
            _ = PersistPreferencesSilentlyAsync();
        }
        if (visible)
        {
            DispatcherQueue.TryEnqueue(() => AiPromptBox.Focus(FocusState.Programmatic));
        }
    }

    private void FitWindowToDisplayWorkArea()
    {
        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (displayArea is not null && displayArea.WorkArea is { Width: > 0, Height: > 0 } area)
        {
            var targetWidth = Math.Min(Math.Max(1100, (int)(area.Width * 0.90)), Math.Max(800, area.Width - 32));
            var targetHeight = Math.Min(Math.Max(720, (int)(area.Height * 0.90)), Math.Max(600, area.Height - 32));
            var posX = area.X + Math.Max(0, (area.Width - targetWidth) / 2);
            var posY = area.Y + Math.Max(0, (area.Height - targetHeight) / 2);
            AppWindow.MoveAndResize(new RectInt32(posX, posY, targetWidth, targetHeight));
        }
        else
        {
            AppWindow.Resize(new SizeInt32(1280, 800));
        }
    }

    private void ClampWorkspaceColumns()
    {
        if (WorkspaceLayout.ActualWidth <= 0)
        {
            return;
        }

        var reserved = 48.0 + 260.0 + (_sideBarVisible ? 4.0 : 0.0) + (_agentVisible ? 4.0 : 0.0);
        var availableForSidebars = Math.Max(220.0, WorkspaceLayout.ActualWidth - reserved);

        if (_sideBarVisible && _agentVisible)
        {
            var sideWidth = Math.Clamp(_savedSideBarWidth, 170.0, Math.Max(170.0, availableForSidebars - 260.0));
            var agentWidth = Math.Clamp(_savedAgentWidth, 250.0, Math.Max(250.0, availableForSidebars - sideWidth));
            SideBarColumn.Width = new GridLength(sideWidth);
            AiColumn.Width = new GridLength(agentWidth);
        }
        else if (_sideBarVisible)
        {
            var sideWidth = Math.Clamp(_savedSideBarWidth, 170.0, Math.Max(170.0, availableForSidebars));
            SideBarColumn.Width = new GridLength(sideWidth);
        }
        else if (_agentVisible)
        {
            var agentWidth = Math.Clamp(_savedAgentWidth, 250.0, Math.Max(250.0, availableForSidebars));
            AiColumn.Width = new GridLength(agentWidth);
        }
    }

    private void UpdateWelcomeColumnsLayout()
    {
        if (WelcomePage.ActualWidth > 0 && WelcomePage.ActualWidth < 560)
        {
            Grid.SetRow(WelcomeStartPanel, 0);
            Grid.SetColumn(WelcomeStartPanel, 0);
            Grid.SetColumnSpan(WelcomeStartPanel, 2);

            Grid.SetRow(WelcomeWalkthroughsPanel, 1);
            Grid.SetColumn(WelcomeWalkthroughsPanel, 0);
            Grid.SetColumnSpan(WelcomeWalkthroughsPanel, 2);
        }
        else
        {
            Grid.SetRow(WelcomeStartPanel, 0);
            Grid.SetColumn(WelcomeStartPanel, 0);
            Grid.SetColumnSpan(WelcomeStartPanel, 1);

            Grid.SetRow(WelcomeWalkthroughsPanel, 0);
            Grid.SetColumn(WelcomeWalkthroughsPanel, 1);
            Grid.SetColumnSpan(WelcomeWalkthroughsPanel, 1);
        }
    }

    private void SearchReplaceToggle_Click(object sender, RoutedEventArgs e)
    {
        ReplaceBox.Visibility = ReplaceBox.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            ShowComingSoon("Search across files");
        }
    }

    private async void CloseTabButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is EditorTab tab)
        {
            await CloseTabAsync(tab);
        }
    }

    private async Task CloseTabAsync(EditorTab tab)
    {
        if (tab.IsDirty)
        {
            var dialog = new ContentDialog
            {
                Title = "Unsaved changes",
                Content = $"Do you want to discard changes to {tab.Name}?",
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

        var index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);

        if (_editorReady)
        {
            PostEditorMessage(new { type = "close", path = tab.Path });
        }

        if (_tabs.Count > 0 && index >= 0)
        {
            TabList.SelectedItem = _tabs[Math.Min(index, _tabs.Count - 1)];
        }
        else
        {
            MenuSave.IsEnabled = false;
            UpdateEditorStatus(null);
            UpdateWelcomeVisibility();
        }
    }

    private void MenuCommand_Click(object sender, RoutedEventArgs e)
    {
        var id = (sender as FrameworkElement)?.Tag as string;
        ExecuteShellCommand(id);
    }

    private async void ExecuteShellCommand(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        switch (id)
        {
            // File
            case "file.newTextFile":
            case "file.newFile":
                if (string.IsNullOrWhiteSpace(_workspacePath))
                {
                    SetStatus("Open a folder first.");
                }
                else
                {
                    NewFileButton_Click(this, new RoutedEventArgs());
                }
                break;
            case "file.newWindow":
                if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
                {
                    Process.Start(new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = true });
                }
                break;
            case "file.openFile":
                await OpenSingleFileFromPickerAsync();
                break;
            case "file.openFolder":
                OpenFolderButton_Click(this, new RoutedEventArgs());
                break;
            case "file.save":
                SaveButton_Click(this, new RoutedEventArgs());
                break;
            case "file.settings":
                AiSettingsButton_Click(this, new RoutedEventArgs());
                break;
            case "file.autoSave":
                ShowComingSoon("Auto Save");
                break;
            case "file.closeEditor":
                if (TabList.SelectedItem is EditorTab activeTab)
                {
                    await CloseTabAsync(activeTab);
                }
                break;
            case "file.closeWindow":
            case "file.exit":
                Close();
                break;
            case "file.openWorkspace":
                ShowComingSoon("Open Workspace from File");
                break;
            case "file.openRecent":
                OpenFolderButton_Click(this, new RoutedEventArgs());
                break;
            case "file.addFolder":
                ShowComingSoon("Add Folder to Workspace");
                break;
            case "file.saveWorkspaceAs":
                ShowComingSoon("Save Workspace As");
                break;
            case "file.duplicateWorkspace":
                ShowComingSoon("Duplicate Workspace");
                break;
            case "file.saveAs":
                ShowComingSoon("Save As");
                break;
            case "file.saveAll":
                ShowComingSoon("Save All");
                break;
            case "file.share":
                ShowComingSoon("Share");
                break;
            case "file.keyboardShortcuts":
                ShowComingSoon("Keyboard Shortcuts");
                break;
            case "file.theme":
                ShowComingSoon("Color Theme");
                break;
            case "file.revert":
                ShowComingSoon("Revert File");
                break;
            case "file.closeFolder":
                await CloseWorkspaceFolderAsync();
                break;

            // Edit -> Monaco actions
            case "edit.undo":
                RunEditorCommand("undo");
                break;
            case "edit.redo":
                RunEditorCommand("redo");
                break;
            case "edit.cut":
                RunEditorCommand("editor.action.clipboardCutAction");
                break;
            case "edit.copy":
                RunEditorCommand("editor.action.clipboardCopyAction");
                break;
            case "edit.paste":
                RunEditorCommand("editor.action.clipboardPasteAction");
                break;
            case "edit.find":
                RunEditorCommand("actions.find");
                break;
            case "edit.replace":
                RunEditorCommand("editor.action.startFindReplaceAction");
                break;
            case "edit.findInFiles":
                ShowSideBarView("search");
                SearchBox.Focus(FocusState.Programmatic);
                break;
            case "edit.replaceInFiles":
                ShowSideBarView("search");
                ReplaceBox.Visibility = Visibility.Visible;
                SearchBox.Focus(FocusState.Programmatic);
                break;
            case "edit.toggleLineComment":
                RunEditorCommand("editor.action.commentLine");
                break;
            case "edit.toggleBlockComment":
                RunEditorCommand("editor.action.blockComment");
                break;
            case "edit.emmet":
                ShowComingSoon("Emmet: Expand Abbreviation");
                break;

            // Selection -> Monaco actions
            case "selection.selectAll":
                RunEditorCommand("editor.action.selectAll");
                break;
            case "selection.expand":
                RunEditorCommand("editor.action.smartSelect.expand");
                break;
            case "selection.shrink":
                RunEditorCommand("editor.action.smartSelect.shrink");
                break;
            case "selection.copyLineUp":
                RunEditorCommand("editor.action.copyLinesUpAction");
                break;
            case "selection.copyLineDown":
                RunEditorCommand("editor.action.copyLinesDownAction");
                break;
            case "selection.moveLineUp":
                RunEditorCommand("editor.action.moveLinesUpAction");
                break;
            case "selection.moveLineDown":
                RunEditorCommand("editor.action.moveLinesDownAction");
                break;
            case "selection.addCursorAbove":
                RunEditorCommand("editor.action.insertCursorAbove");
                break;
            case "selection.addCursorBelow":
                RunEditorCommand("editor.action.insertCursorBelow");
                break;
            case "selection.addNextOccurrence":
                RunEditorCommand("editor.action.addSelectionToNextFindMatch");
                break;
            case "selection.selectAllOccurrences":
                RunEditorCommand("editor.action.selectHighlights");
                break;

            // View
            case "view.commandPalette":
                RunEditorCommand("editor.action.quickCommand");
                break;
            case "view.openView":
                ShowComingSoon("Open View");
                break;
            case "view.toggleSidebar":
                SetSideBarVisible(!_sideBarVisible);
                break;
            case "view.togglePanel":
                SetPanelVisible(!_panelVisible);
                break;
            case "view.toggleAgent":
                SetAgentVisible(!_agentVisible);
                break;
            case "view.toggleStatusBar":
                _statusBarVisible = !_statusBarVisible;
                RootGrid.RowDefinitions[2].Height = new GridLength(_statusBarVisible ? 22 : 0);
                break;
            case "view.maximizePanel":
                SetPanelVisible(true);
                _panelMaximized = !_panelMaximized;
                if (_panelMaximized)
                {
                    if (PanelRow.ActualHeight > 0)
                    {
                        _savedPanelHeight = new GridLength(PanelRow.ActualHeight);
                    }
                    EditorRow.Height = new GridLength(0);
                    PanelRow.Height = new GridLength(1, GridUnitType.Star);
                }
                else
                {
                    EditorRow.Height = new GridLength(1, GridUnitType.Star);
                    PanelRow.Height = _savedPanelHeight;
                }
                break;
            case "view.toggleMinimap":
                _minimap = !_minimap;
                if (_editorReady)
                {
                    PostEditorMessage(new { type = "options", options = new { minimap = new { enabled = _minimap } } });
                }
                SetStatus(_minimap ? "Minimap enabled." : "Minimap hidden.");
                break;
            case "view.wordWrap":
                _wordWrap = !_wordWrap;
                if (_editorReady)
                {
                    PostEditorMessage(new { type = "options", options = new { wordWrap = _wordWrap ? "on" : "off" } });
                }
                SetStatus(_wordWrap ? "Word Wrap enabled." : "Word Wrap disabled.");
                break;
            case "view.explorer":
                ShowSideBarView("explorer");
                break;
            case "view.search":
                ShowSideBarView("search");
                break;
            case "view.scm":
                ShowSideBarView("scm");
                break;
            case "view.run":
                ShowSideBarView("run");
                break;
            case "view.extensions":
                ShowSideBarView("extensions");
                break;
            case "view.problems":
                ShowPanelTab("problems");
                break;
            case "view.output":
                ShowPanelTab("output");
                break;
            case "view.debugConsole":
                ShowPanelTab("debug");
                break;
            case "view.terminal":
                ShowPanelTab("terminal");
                break;
            case "view.zoomIn":
                ShowComingSoon("Zoom In");
                break;
            case "view.zoomOut":
                ShowComingSoon("Zoom Out");
                break;

            // Go
            case "go.symbol":
                RunEditorCommand("editor.action.quickOutline");
                break;
            case "go.definition":
                RunEditorCommand("editor.action.revealDefinition");
                break;
            case "go.line":
                RunEditorCommand("editor.action.gotoLine");
                break;
            case "go.nextProblem":
                RunEditorCommand("editor.action.marker.next");
                break;
            case "go.back":
                ShowComingSoon("Go Back");
                break;
            case "go.forward":
                ShowComingSoon("Go Forward");
                break;
            case "go.file":
                ShowComingSoon("Go to File");
                break;

            // Run
            case "run.start":
            case "run.withoutDebugging":
            case "run.stop":
            case "run.restart":
            case "run.addConfiguration":
            case "run.toggleBreakpoint":
                ShowSideBarView("run");
                ShowComingSoon("Run and Debug");
                break;

            // Terminal
            case "terminal.new":
                ShowPanelTab("terminal");
                CreateTerminalSession();
                break;
            case "terminal.toggle":
                if (_panelVisible && _activePanelTab == "terminal")
                {
                    SetPanelVisible(false);
                }
                else
                {
                    ShowPanelTab("terminal");
                    FocusActiveTerminal();
                }
                break;
            case "terminal.clear":
                ClearActiveTerminal();
                break;
            case "terminal.kill":
                KillActiveTerminal();
                break;
            case "terminal.split":
                ShowComingSoon("Split Terminal");
                break;
            case "terminal.runTask":
                ShowComingSoon("Run Task");
                break;
            case "terminal.runActiveFile":
                ShowComingSoon("Run Active File");
                break;
            case "terminal.configureTasks":
                ShowComingSoon("Configure Tasks");
                break;

            // Explorer & Agent toolbar actions
            case "explorer.refresh":
                RefreshWorkspaceTree();
                break;
            case "explorer.collapseAll":
                CollapseAllDirectories();
                break;
            case "explorer.newFolder":
                BeginInlineExplorerCreate(isDirectory: true);
                break;
            case "explorer.actions":
                ShowComingSoon("Explorer Actions");
                break;
            case "agent.newChat":
                await StartNewAgentChatAsync();
                break;
            case "agent.toggleMode":
                await SetAgentEditModeAsync(
                    _aiSettings.EditMode == AiEditMode.Auto ? AiEditMode.Review : AiEditMode.Auto);
                break;

            // Help
            case "help.welcome":
                _forceWelcome = true;
                UpdateWelcomeVisibility();
                break;
            case "help.showAllCommands":
                RunEditorCommand("editor.action.quickCommand");
                break;
            case "help.docs":
                ShowComingSoon("Documentation");
                break;
            case "help.releaseNotes":
                ShowComingSoon("Release Notes");
                break;
            case "help.keyboardShortcuts":
                ShowComingSoon("Keyboard Shortcuts Reference");
                break;
            case "help.reportIssue":
                ShowComingSoon("Report Issue");
                break;
            case "help.about":
                await ShowAboutDialogAsync();
                break;

            default:
                ShowComingSoon(id);
                break;
        }
    }

    private async Task OpenSingleFileFromPickerAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var file = await picker.PickSingleFileAsync();
        if (file is not null)
        {
            await OpenFileAsync(file.Path);
        }
    }

    private async Task ShowAboutDialogAsync()
    {
        var rawVersion = typeof(MainWindow).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        var displayVersion = string.IsNullOrWhiteSpace(rawVersion)
            ? (typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.1.0")
            : rawVersion.Split('+')[0];

        var dialog = new ContentDialog
        {
            Title = "AIIDE",
            Content = $"Version {displayVersion}\nBuilt with .NET 10, WinUI 3, and Monaco Editor.",
            CloseButtonText = "OK",
            XamlRoot = RootGrid.XamlRoot
        };
        await dialog.ShowAsync();
    }

    private void RunEditorCommand(string monacoId)
    {
        if (!_editorReady || TabList.SelectedItem is not EditorTab)
        {
            SetStatus("Open a file to use this command.");
            return;
        }

        _forceWelcome = false;
        UpdateWelcomeVisibility();
        PostEditorMessage(new { type = "command", id = monacoId });
    }

    private void ShowComingSoon(string featureName)
    {
        SetStatus($"{featureName} is coming soon.");
    }

    private void UpdateWelcomeVisibility()
    {
        var showWelcome = _tabs.Count == 0 || _forceWelcome;
        WelcomePage.Visibility = showWelcome ? Visibility.Visible : Visibility.Collapsed;
        EditorWebView.Visibility = showWelcome ? Visibility.Collapsed : Visibility.Visible;
        if (_tabs.Count == 0)
        {
            BreadcrumbText.Text = string.Empty;
        }
    }

    private void UpdateExplorerEmptyState()
    {
        var hasWorkspace = !string.IsNullOrWhiteSpace(_workspacePath);
        NoFolderPanel.Visibility = hasWorkspace ? Visibility.Collapsed : Visibility.Visible;
        FileList.Visibility = hasWorkspace ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateEditorStatus(EditorTab? tab)
    {
        if (tab is null)
        {
            LanguageStatusText.Text = "Plain Text";
            EolStatusText.Text = "CRLF";
            CursorStatusText.Text = "Ln 1, Col 1";
            BreadcrumbText.Text = string.Empty;
            return;
        }

        LanguageStatusText.Text = FileLanguageCatalog.Detect(tab.Name).Name;
        EolStatusText.Text = tab.Content.Contains("\r\n", StringComparison.Ordinal) ? "CRLF" : "LF";
        CursorStatusText.Text = "Ln 1, Col 1";

        var displayPath = !string.IsNullOrWhiteSpace(_workspacePath)
            ? Path.GetRelativePath(_workspacePath, tab.Path)
            : tab.Name;
        var segments = displayPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        BreadcrumbText.Text = string.Join("  \u203A  ", segments);
    }

    private void CollapseAllDirectories()
    {
        foreach (var entry in _rootEntries)
        {
            CollapseEntryRecursive(entry);
        }
        RefreshVisibleEntries();
    }

    private static void CollapseEntryRecursive(ExplorerEntry entry)
    {
        if (!entry.IsDirectory)
        {
            return;
        }
        entry.IsExpanded = false;
        if (entry.Children is null)
        {
            return;
        }
        foreach (var child in entry.Children)
        {
            CollapseEntryRecursive(child);
        }
    }
}
