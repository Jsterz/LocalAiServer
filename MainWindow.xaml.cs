using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LocalAiServer.Models;
using LocalAiServer.Services;
using LocalAiServer.Services.Harness.ImageGen;
using Microsoft.Win32;

namespace LocalAiServer;

public partial class MainWindow : Window
{
    private const int MaxLogLength = 128_000;
    private const int MaxPendingLogLines = 10_000;
    private const int MaxPendingLogChars = 64_000;
    private const int MaxLogLineChars = 1_024;
    private const int MaxLogTrimKeepChars = 64_000;

    private readonly SettingsService _settingsService;
    private readonly EngineServerManager _server;
    private readonly EngineInstallService _engineInstaller = new();
    private readonly ModelDownloadService _modelDownloader = new();
    private readonly EngineUpdateService _engineUpdateService = new();
    private readonly DownloadLinkOverrideStore _downloadLinkOverrides = DownloadLinkOverrideStore.Load();
    private readonly DownloadHealthService _healthService;
    private readonly ResourceStore _resources = new();
    private readonly ChatController _chatController;
    private SelfTrainingRunner? _selfTrainingRunner;
    private SelfTrainingExecutor? _selfTrainingExecutor;
    private CancellationTokenSource? _selfTrainingCts;
    private readonly WebChatServer _webChat;
    private readonly QuickChatWindow _quickChat;
    private readonly StatusView _statusView;
    private StatusWindow? _statusWindow;
    private GlobalHotkeyService? _hotkey;

    private bool _forceClose;
    private bool _trayHintShown;
    private bool _suppressAutoLoad;
    private int _refreshModelsGeneration;

    // One condenser instance sits in front of the queue: progress families,
    // repeated warnings, successful-action diagnostics and similar-line coalescing.
    private readonly LogCondenser _logCondenser = new();
    private string? _lastLogKey;
    private int _dupLogCount;

    // Queued log lines, drained to the log views in one batch on a timer (see FlushPendingLog).
    private readonly List<string> _pendingLog = [];
    private readonly DispatcherTimer _logTimer;
    private string _logText = "";
    private int _pendingLogChars;
    private int _logBigChars;

    private string _currentHotkey = HotkeyGesture.DefaultGesture;
    private bool _capturingHotkey;

    /// <summary>True while controls are being filled from saved settings; auto-save handlers ignore those changes.</summary>
    private bool _loadingSettings;

    /// <summary>One engine operation (install or uninstall) at a time; all other engine buttons are disabled meanwhile.</summary>
    private bool _engineOperationInProgress;
    private InstallableEngine? _busyEngine;
    private bool _busyEngineUninstalling;
    private CancellationTokenSource? _engineInstallCts;
    private bool _engineInstallStopping;
    private bool _engineUpdateInProgress;
    private EngineLaunchTuning.ContextFitError? _pendingContextFitError;
    private int _contextRetryCount;
    private bool _clampContextOnNextStart;

    /// <summary>True when at least one local AI engine (Basalt / llama.cpp) is detected on this PC.</summary>
    public bool HasEngineInstalled { get; private set; }

    private bool _pcSpecsLoaded;
    private bool _pcSpecsLoading;

    /// <summary>Last PC specs read for About.</summary>
    private List<(string Label, string Value)>? _cachedSpecs;

    /// <summary>Current content-panel width; computed by <see cref="UpdatePanelWidths"/>.</summary>
    private double _sidePanelWidth = 560;

    /// <summary>Fixed width of the menu sidebar when it is docked beside a content panel.</summary>
    private const double MenuSidebarWidth = 322;

    /// <summary>Room a content panel needs before the menu docks beside it instead of becoming a page.</summary>
    private const double MinSideBySideContentWidth = 380;

    /// <summary>Client width at which the menu and a content panel fit side by side.</summary>
    private const double SideBySideMinWidth = MenuSidebarWidth + MinSideBySideContentWidth;

    /// <summary>Client-area width: panels are arranged inside the window frame, so outer ActualWidth would offset them asymmetrically.</summary>
    private double ClientWidth => RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : ActualWidth;

    /// <summary>True when the menu and panels sit side by side (wide enough in either orientation).</summary>
    private bool IsSideBySideLayout => ClientWidth >= SideBySideMinWidth;

    private static readonly Regex LogTimestampRegex = new(@"^\d+(\.\d+){3}\s+[IEW]\s+", RegexOptions.Compiled);
    private static readonly Regex SplitPartRegex = new(@"-(\d{5})-of-\d{5}\.gguf$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private enum MenuPage { None, Settings, Status, Ai, About }

    private MenuPage _activeMenuPage = MenuPage.None;

    /// <summary>True while the menu panel's open/close width animation is running.</summary>
    private bool _menuAnimating;

    /// <summary>True when the current menu animation is closing the panel.</summary>
    private bool _menuClosing;

    /// <summary>Generation of the current menu animation so a superseded Completed handler cannot clobber a newer one.</summary>
    private int _menuAnimationVersion;

    /// <summary>Target width the menu panel expands to (322px sidebar, or the full client width in narrow layout).</summary>
    private double MenuPanelTargetWidth()
    {
        var width = IsSideBySideLayout ? MenuSidebarWidth : ClientWidth;
        return width > 0 ? width : MenuSidebarWidth;
    }

    /// <summary>Tab waiting to expand once the currently open tab has contracted (tab switching).</summary>
    private MenuPage _pendingMenuPage = MenuPage.None;
    private bool _pendingScrollToInstall;

    /// <summary>Drops a deferred tab show (superseded by a direct show, a tab ✕, or closing the menu).</summary>
    private void CancelPendingPanelShow()
    {
        _pendingMenuPage = MenuPage.None;
        _pendingScrollToInstall = false;
    }

    /// <summary>Expands the tab deferred by a tab switch, once the previous tab has fully contracted.</summary>
    private void ShowPendingPanel()
    {
        var page = _pendingMenuPage;
        var scrollToInstall = _pendingScrollToInstall;
        CancelPendingPanelShow();
        switch (page)
        {
            case MenuPage.Settings: ShowSettingsPanel(); break;
            case MenuPage.Status: ShowStatusPanel(); break;
            case MenuPage.Ai: ShowAiPanel(scrollToInstall: scrollToInstall); break;
            case MenuPage.About: ShowAboutPanel(); break;
        }
    }

    public MainWindow(SettingsService settingsService, EngineServerManager server)
    {
        InitializeComponent();

        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _logTimer.Tick += (_, _) => FlushPendingLog();

        // Fit inside the work area on smaller/portrait screens: the default 1120x760
        // would hang off the right/bottom edge of e.g. a 1080-wide portrait display.
        var workArea = SystemParameters.WorkArea;
        if (Width > workArea.Width) Width = workArea.Width;
        if (Height > workArea.Height) Height = workArea.Height;

        _settingsService = settingsService;
        _server = server;
        Topmost = settingsService.Settings.AlwaysOnTop;

        // Apply any persisted download-link repairs to the model catalog before the
        // download window or health check reads it.
        ModelCatalog.UseLinkOverrides(_downloadLinkOverrides);
        _healthService = new DownloadHealthService(_downloadLinkOverrides);

        // The network chat server calls this from background threads, so it must
        // marshal the ModelCombo access to the UI thread (see GetModelNameForChat).
        Func<string> modelNameForChat = GetModelNameForChat;

        // One chat controller backs both the main ChatView and the quick-chat
        // popup, so the two windows always mirror the same conversation.
        _chatController = new ChatController(
            settingsService,
            server,
            _resources,
            modelNameForChat: modelNameForChat,
            ownerProvider: () => _quickChat is { IsVisible: true } ? _quickChat : this,
            log: AppendLog,
            trainingStore: (System.Windows.Application.Current as App)?.TrainingStore,
            systemLogExportProvider: BuildSystemLogExportForCommand);
        MainChatView.Controller = _chatController;
        _chatController.SelfTrainingCommand += OnSelfTrainingCommand;
        ChatView.ArtifactsRoot = SettingsService.ResolveRuntimePath(_settingsService.Settings.ArtifactsFolder);

        // Network chat on the LAN (page served while the app is open).
        _webChat = new WebChatServer(
            settingsProvider: () => _settingsService.Settings,
            stateProvider: () => _server.State,
            chatTargetProvider: () => ChatTargetResolver.Resolve(
                _settingsService.Settings, _server.Port, GetModelNameForChat()),
            resources: _resources,
            log: AppendLog,
            readOnlyToolExecutor: _chatController.ExecuteBrowserReadToolAsync,
            contextTokensProvider: () => _server.EffectiveContextTokens(_settingsService.Settings),
            enginePortProvider: () => _server.Port);

        _quickChat = new QuickChatWindow { Controller = _chatController };

        _statusView = new StatusView(
            settingsProvider: () => _settingsService.Settings,
            server: _server,
            webChat: _webChat,
            chat: _chatController,
            modelNameForChat: modelNameForChat);
        _statusView.CloseRequested += CloseStatusPanel;
        _statusView.PopOutRequested += OpenStatusWindow;
        _statusView.ExpandRequested += () => ExpandLog_Click(this, new RoutedEventArgs());
        StatusPanel.Child = _statusView;

        AboutVersionText.Text = AppInfo.VersionText;
        MenuVersionText.Text = AppInfo.VersionText;

        SourceInitialized += (_, _) =>
        {
            WindowTheme.ApplyTitleBar(this);
            _hotkey = new GlobalHotkeyService(new WindowInteropHelper(this).Handle, ToggleQuickChat);
            var gesture = _settingsService.Settings.QuickChatHotkey;
            if (!_hotkey.TryApply(gesture, out var error))
            {
                AppendLog($"[app] Quick chat hotkey {HotkeyGesture.DisplayFor(gesture)} unavailable: {error}");
            }
        };
        Closed += (_, _) =>
        {
            ThemeManager.ThemeChanged -= ThemeManager_ThemeChanged;
            // Final queue flush: release pending condenser summaries before stopping the timer.
            FlushLogCondenser();
            FlushPendingLog();
            _logTimer.Stop();
            _statusWindow?.ForceClose();
            _hotkey?.Dispose();
            _webChat.Dispose();
        };
        ThemeManager.ThemeChanged += ThemeManager_ThemeChanged;

        _server.StateChanged += (_, state) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (state == ServerState.Failed) TryAutoRetryLowerContext();
            UpdateServerUi();
            UpdateWebChatServer();

            // Index the Resources reference material (metadata only) whenever the server starts.
            if (state == ServerState.Running)
            {
                _contextRetryCount = 0;
                _pendingContextFitError = null;
                _ = Task.Run(() => _resources.ReloadAsync(_settingsService.Settings.ResourcesFolder, AppendLog));
            }

        }));
        _server.LogReceived += (_, line) => OnServerLog(line);

        SizeChanged += (_, _) => UpdatePanelWidths();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;

        UpdateAiSourceUi();
        UpdateServerUi();
    }

    // ---------------------------------------------------------------------
    // Window / tray plumbing
    // ---------------------------------------------------------------------

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdatePanelWidths();
        MainChatView.FocusInput();

        // Model listing and the LAN listener used to run in the constructor, before
        // Show(): an exception there left a window the app never showed. Run them here
        // instead, behind the visible window, and let RefreshModelsAsync log failures.
        await RefreshModelsAsync();
        if (_settingsService.Settings.AutoCheckUpdatesOnStartup)
        {
            // "Auto update on start-up": run the same update + link health check as the
            // button, but install available updates without prompting.
            _ = CheckForUpdatesAsync(autoUpdate: true);
        }
        try
        {
            UpdateWebChatServer();
        }
        catch (Exception ex)
        {
            AppendLog("[app] Could not start the network chat server: " + ex.Message);
        }

        if (_settingsService.Settings.IsRemoteMode)
        {
            AppendLog($"[app] Remote mode: chatting with {_settingsService.Settings.RemoteProvider} ({(string.IsNullOrWhiteSpace(_settingsService.Settings.RemoteModel) ? "no model picked yet" : _settingsService.Settings.RemoteModel)}). No local server is started.");
            return;
        }

        if (!HasEngineInstalled)
        {
            AppendLog("[app] No local AI engine found on this PC. Install an engine from the AI panel in the ☰ menu, then press Re-check. Server and chat controls stay disabled until an engine is detected (or switch to Remote in Settings).");
            return;
        }

        var settings = _settingsService.Settings;
        var model = (ModelCombo.ItemsSource as IEnumerable<ModelItem>)?.FirstOrDefault(m =>
            string.Equals(m.Path, settings.LastModelPath, StringComparison.OrdinalIgnoreCase));

        if (model is not null)
        {
            _suppressAutoLoad = true;
            try { ModelCombo.SelectedItem = model; }
            finally { _suppressAutoLoad = false; }
        }

        AppendLog("[app] Local engine is not started automatically. Press Start in the header to load the model and launch the engine.");
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_forceClose) return;

        var settings = _settingsService.Settings;
        if (!settings.MinimizeToTrayOnClose) return;

        e.Cancel = true;

        if (settings.MinimizeToTrayOnMinimize)
        {
            // Minimize to tray is also enabled, so closing hides to the tray as well.
            Hide();
            ShowTrayHintOnce();
        }
        else
        {
            // Only minimize-on-close is enabled: minimize normally to the taskbar.
            WindowState = WindowState.Minimized;
        }
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _settingsService.Settings.MinimizeToTrayOnMinimize)
        {
            Hide();
            ShowTrayHintOnce();
        }
    }

    private void ShowTrayHintOnce()
    {
        if (_trayHintShown) return;
        _trayHintShown = true;
        (System.Windows.Application.Current as App)?.Tray?
            .ShowBalloon("Local AI Server", "Still running in the tray. Right-click the icon to exit.");
    }

    /// <summary>Restores the window from the tray.</summary>
    public void ShowFromTray()
    {
        _quickChat.HideQuickChat();
        Show();
        WindowState = WindowState.Normal;
        Activate();
        // Briefly force the window forward, then keep the user's Always on top preference.
        Topmost = true;
        Topmost = _settingsService.Settings.AlwaysOnTop;
        Focus();
        MainChatView.FocusInput();
        UpdateTaskTopmost();
    }

    /// <summary>
    /// Toggles the quick-chat popup (tray single-click / global hotkey).
    /// Only one chat window is ever visible: opening the popup sends the
    /// main window back to the tray (and ShowFromTray hides the popup).
    /// </summary>
    public void ToggleQuickChat()
    {
        if (_quickChat.IsVisible)
        {
            _quickChat.HideQuickChat();
            UpdateTaskTopmost();
            return;
        }

        Hide();
        _quickChat.ShowNearTray();
        UpdateTaskTopmost();
    }

    public void HideQuickChat() => _quickChat.HideQuickChat();

    /// <summary>Closes the window without the minimize-to-tray behaviour (used by tray Exit).</summary>
    public void ForceClose()
    {
        _statusWindow?.ForceClose();
        _quickChat.ForceClose();
        _forceClose = true;
        Close();
    }

    // ---------------------------------------------------------------------
    // Server
    // ---------------------------------------------------------------------

    private async void ToggleServer_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsService.Settings.IsRemoteMode) return;
        if (_server.State is ServerState.Running or ServerState.Starting)
        {
            await StopServerAsync();
        }
        else
        {
            await StartServerAsync();
        }
    }

    private void MenuBtn_Click(object sender, RoutedEventArgs e)
    {
        // Ignore clicks while the slide animation is running so rapid repeated clicks
        // cannot restart or conflict with the in-flight width animation.
        if (_menuAnimating) return;

        if (MenuPanel.Visibility == Visibility.Visible)
        {
            CloseMenuAndSettings();
            return;
        }

        // Opening the menu only slides the sidebar in; a tab opens when the user picks it.
        ShowMenuPanel();

        UpdateMenuButtonState();
        UpdateMenuTabStates();
    }

    /// <summary>Shows the menu panel with a leftward width slide (0 → sidebar/page width, EaseOut, 180 ms).</summary>
    private void ShowMenuPanel(bool animate = true, Action? onShown = null)
    {
        if (MenuPanel.Visibility == Visibility.Visible && !_menuClosing)
        {
            onShown?.Invoke();
            return;
        }

        var version = ++_menuAnimationVersion;
        var targetWidth = MenuPanelTargetWidth();
        if (!animate)
        {
            _menuAnimating = false;
            _menuClosing = false;
            MenuPanel.BeginAnimation(WidthProperty, null);
            MenuPanel.Width = targetWidth;
            MenuPanel.Visibility = Visibility.Visible;
            onShown?.Invoke();
            return;
        }

        _menuAnimating = true;
        _menuClosing = false;
        MenuPanel.BeginAnimation(WidthProperty, null);
        MenuPanel.Width = 0;
        MenuPanel.Visibility = Visibility.Visible;
        var showAnimation = new DoubleAnimation(0, targetWidth, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        showAnimation.Completed += (_, _) =>
        {
            if (version != _menuAnimationVersion) return;
            _menuAnimating = false;
            _menuClosing = false;
            MenuPanel.BeginAnimation(WidthProperty, null);
            MenuPanel.Width = MenuPanelTargetWidth();
            UpdateMenuButtonState();
            onShown?.Invoke();
        };
        MenuPanel.BeginAnimation(WidthProperty, showAnimation);
    }

    /// <summary>Hides the menu panel with a rightward width slide (ActualWidth → 0, EaseIn, 150 ms), then collapses it.</summary>
    private void HideMenuPanel(bool animate = true)
    {
        if (MenuPanel.Visibility != Visibility.Visible) return;

        if (!animate)
        {
            _menuAnimationVersion++;
            _menuAnimating = false;
            _menuClosing = false;
            MenuPanel.BeginAnimation(WidthProperty, null);
            MenuPanel.Width = MenuPanelTargetWidth();
            MenuPanel.Visibility = Visibility.Collapsed;
            UpdateMenuButtonState();
            return;
        }

        // Already sliding out: let that animation finish instead of restarting it.
        if (_menuAnimating && _menuClosing) return;

        var currentWidth = MenuPanel.ActualWidth > 0 ? MenuPanel.ActualWidth : MenuPanel.Width;
        if (double.IsNaN(currentWidth) || currentWidth <= 0) currentWidth = MenuPanelTargetWidth();
        var version = ++_menuAnimationVersion;
        _menuAnimating = true;
        _menuClosing = true;
        var hideAnimation = new DoubleAnimation(currentWidth, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        hideAnimation.Completed += (_, _) =>
        {
            if (version != _menuAnimationVersion) return;
            _menuAnimating = false;
            _menuClosing = false;
            MenuPanel.BeginAnimation(WidthProperty, null);
            MenuPanel.Width = MenuPanelTargetWidth();
            MenuPanel.Visibility = Visibility.Collapsed;
            UpdateMenuButtonState();
        };
        MenuPanel.BeginAnimation(WidthProperty, hideAnimation);
    }

    /// <summary>Shows the menu panel if it is hidden (or still sliding out) for a direct tab/panel open path.</summary>
    private void ShowMenuPanelIfHidden()
    {
        if (MenuPanel.Visibility == Visibility.Visible && !_menuClosing) return;
        ShowMenuPanel();
    }

    private void CloseMenuAndSettings()
    {
        CancelPendingPanelShow();

        // Two-tier retraction: when a page panel is expanded it slides closed first, and
        // only once it has fully retracted does the menu itself slide away. With no page
        // open the menu closes straight away.
        Action closeMenu = () => HideMenuPanel(animate: true);
        switch (_activeMenuPage)
        {
            case MenuPage.Settings: HideSettingsPanel(animate: true, onHidden: closeMenu); break;
            case MenuPage.Status: HideStatusPanel(animate: true, onHidden: closeMenu); break;
            case MenuPage.Ai: HideAiPanel(animate: true, onHidden: closeMenu); break;
            case MenuPage.About: HideAboutPanel(animate: true, onHidden: closeMenu); break;
            default: closeMenu(); break;
        }
        UpdateMenuTabStates();
    }

    /// <summary>The header menu button stays in place while the menu is open, shown bright/highlighted.</summary>
    private void UpdateMenuButtonState()
    {
        var open = MenuPanel.Visibility == Visibility.Visible;
        MenuBtn.Background = (Brush)FindResource(open ? "AccentBrush" : "CardHoverBrush");
        MenuBtn.Foreground = (Brush)FindResource(open ? "AccentForegroundBrush" : "TextBrush");
        MenuBtn.FontWeight = open ? FontWeights.SemiBold : FontWeights.Normal;
        MenuBtn.RenderTransform = null;
    }

    /// <summary>Highlights the menu tab whose page is currently open.</summary>
    private void UpdateMenuTabStates()
    {
        ApplyMenuTabState(StatusTab, _activeMenuPage == MenuPage.Status,
            "TabStatusBrush", "TabStatusBorderBrush");
        ApplyMenuTabState(SettingsTab, _activeMenuPage == MenuPage.Settings,
            "TabSettingsBrush", "TabSettingsBorderBrush");
        ApplyMenuTabState(AiTab, _activeMenuPage == MenuPage.Ai,
            "TabStatusBrush", "TabStatusBorderBrush");
        ApplyMenuTabState(AboutTab, _activeMenuPage == MenuPage.About,
            "TabAboutBrush", "TabAboutBorderBrush");
    }

    private void ApplyMenuTabState(Button tab, bool active, string activeBackgroundKey, string activeBorderKey)
    {
        tab.Background = (Brush)FindResource(active ? activeBackgroundKey : "TabInactiveBrush");
        tab.BorderBrush = active ? (Brush)FindResource(activeBorderKey) : Brushes.Transparent;
        tab.Foreground = (Brush)FindResource(active ? "TextBrush" : "LabelBrush");
    }

    /// <summary>Re-applies code-set theme colours and rebuilds dynamic status content after a theme switch.</summary>
    private void ThemeManager_ThemeChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ThemeManager_ThemeChanged));
            return;
        }

        UpdateMenuButtonState();
        UpdateMenuTabStates();
        UpdateServerUi();
        _statusView?.Refresh();
    }

    private void MenuSettings_Click(object sender, RoutedEventArgs e)
    {
        if (IsMenuPageOpen(MenuPage.Settings))
        {
            CloseSettings_Click(sender, e);
            return;
        }

        ShowSettingsPanel();
    }

    /// <summary>✕ in the Settings tab header: back to the menu (which stays open underneath).</summary>
    private void CloseSettings_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPanelShow();
        HideSettingsPanel();
    }

    private void MenuStatus_Click(object sender, RoutedEventArgs e)
    {
        if (IsMenuPageOpen(MenuPage.Status))
        {
            CloseStatusPanel();
            return;
        }

        ShowStatusPanel();
    }

    private void CloseStatusPanel()
    {
        CancelPendingPanelShow();
        HideStatusPanel();
    }

    private void MenuAi_Click(object sender, RoutedEventArgs e)
    {
        if (IsMenuPageOpen(MenuPage.Ai))
        {
            CloseAi_Click(sender, e);
            return;
        }

        ShowAiPanel();
    }

    /// <summary>✕ in the AI tab header: back to the menu (which stays open underneath).</summary>
    private void CloseAi_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPanelShow();
        HideAiPanel();
    }

    private void MenuAbout_Click(object sender, RoutedEventArgs e)
    {
        if (IsMenuPageOpen(MenuPage.About))
        {
            CloseAbout_Click(sender, e);
            return;
        }

        ShowAboutPanel();
    }

    /// <summary>✕ in the About tab header: back to the menu (which stays open underneath).</summary>
    private void CloseAbout_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPanelShow();
        HideAboutPanel();
    }

    /// <summary>True when the menu item for <paramref name="page"/> is currently open.</summary>
    private bool IsMenuPageOpen(MenuPage page) => page switch
    {
        MenuPage.Settings => _activeMenuPage == page || SettingsPanel.Visibility == Visibility.Visible,
        MenuPage.Status => _activeMenuPage == page || StatusPanel.Visibility == Visibility.Visible,
        MenuPage.Ai => _activeMenuPage == page || AiPanel.Visibility == Visibility.Visible,
        MenuPage.About => _activeMenuPage == page || AboutPanel.Visibility == Visibility.Visible,
        _ => false
    };

    // Wheel over card pages scrolls the page so cards below the fold are always reachable;
    // a drop-down keeps the wheel to scroll its own items, and a scrollable multiline text
    // box keeps it first.
    private void PageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer viewer) ResponsiveCardPanel.HandleMouseWheel(viewer, e);
    }

    /// <summary>
    /// Closes the open menu (and any expanded page) when the user presses anywhere
    /// outside the menu surface: the menu sidebar, its expanded page panel, or the
    /// header menu button (which toggles the menu itself). Submenu controls,
    /// including popup-hosted controls such as open combo-box dropdowns, count as
    /// part of the menu.
    /// </summary>
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (MenuPanel.Visibility != Visibility.Visible || _menuClosing) return;

        if (e.OriginalSource is DependencyObject source && IsInsideMenuSurface(source)) return;
        if (IsPointInsideMenuSurface(e.GetPosition(RootGrid))) return;

        CloseMenuAndSettings();
    }

    private bool IsInsideMenuSurface(DependencyObject source)
    {
        return IsInside(source, MenuPanel) ||
               IsInside(source, SettingsPanel) ||
               IsInside(source, StatusPanel) ||
               IsInside(source, AiPanel) ||
               IsInside(source, AboutPanel) ||
               IsInside(source, MenuBtn);
    }

    /// <summary>True when the click position lies over any visible menu surface (fallback for templated/popup hit tests).</summary>
    private bool IsPointInsideMenuSurface(Point pointInRoot)
    {
        foreach (var surface in new FrameworkElement[] { MenuPanel, SettingsPanel, StatusPanel, AiPanel, AboutPanel, MenuBtn })
        {
            if (!surface.IsVisible || surface.ActualWidth <= 0 || surface.ActualHeight <= 0) continue;
            var point = RootGrid.TranslatePoint(pointInRoot, surface);
            if (point is { X: >= 0, Y: >= 0 } &&
                point.X <= surface.ActualWidth &&
                point.Y <= surface.ActualHeight)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="source"/> is <paramref name="container"/> or one of its
    /// visual, logical, templated or popup descendants (popups, such as combo-box
    /// dropdowns, live in a separate visual tree linked through their placement target).
    /// </summary>
    private static bool IsInside(DependencyObject source, DependencyObject container)
    {
        var visited = new HashSet<DependencyObject>();
        var pending = new Stack<DependencyObject>();
        pending.Push(source);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current)) continue;
            if (ReferenceEquals(current, container)) return true;

            var visualParent = current is Visual visual ? VisualTreeHelper.GetParent(visual) : null;
            if (visualParent is not null) pending.Push(visualParent);

            var logicalParent = LogicalTreeHelper.GetParent(current);
            if (logicalParent is not null && !ReferenceEquals(logicalParent, visualParent))
            {
                pending.Push(logicalParent);
            }

            if (current is FrameworkElement { TemplatedParent: not null } element)
            {
                pending.Push(element.TemplatedParent);
            }

            if (current is Popup { PlacementTarget: not null } popup)
            {
                pending.Push(popup.PlacementTarget);
            }
        }

        return false;
    }

    public Task StartServerFromTrayAsync() => StartServerAsync(silent: true);

    public Task StopServerFromTrayAsync() => StopServerAsync();

    private async Task StartServerAsync(bool silent = false)
    {
        if (_settingsService.Settings.IsRemoteMode)
        {
            AppendLog("[app] Remote mode is selected, so no local server is started. Switch back to Local engine in Settings → AI settings to use a local engine.");
            return;
        }

        if (_server.State is ServerState.Running or ServerState.Starting) return;

        var clampContextOnly = _clampContextOnNextStart;
        _clampContextOnNextStart = false;
        if (!clampContextOnly)
        {
            _contextRetryCount = 0;
            _pendingContextFitError = null;
        }

        if (!HasEngineInstalled)
        {
            AppendLog("[app] No local AI engine is installed on this PC, so the server cannot start. Install an engine from the AI panel in the ☰ menu.");
            if (!silent) ShowAiPanel(scrollToInstall: true);
            return;
        }

        var settings = _settingsService.Settings;
        var descriptor = EngineCatalog.Get(settings.EngineKindValue);

        ModelItem? model = ModelCombo.SelectedItem as ModelItem;
        if (model is null)
        {
            // The Start button is disabled without a selected model; this guard only
            // covers programmatic/tray calls. No popup warning.
            AppendLog("[app] No model selected. Pick a model or press Download in the AI panel (☰) before starting.");
            UpdateServerUi();
            return;
        }

        AutoTuneLocalLaunch(settings, model.Path, clampContextOnly);

        var modelBlocked = ModelCatalog.LaunchBlockedReason(
            descriptor.Kind, model.Path, PcHardware.Detect().VramGb);
        if (modelBlocked is not null)
        {
            AppendLog("[app] " + modelBlocked);
            if (!silent)
            {
                MessageBox.Show(this, modelBlocked, $"{descriptor.DisplayName} cannot load this model",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            UpdateServerUi();
            return;
        }

        var engineExe = descriptor.FindExecutable(settings);

        if (engineExe is null)
        {
            var message =
                $"{descriptor.DisplayName} was not found. Install it so its server command works on this machine " +
                "(PATH or next to your models folder), then reopen this app.";
            AppendLog("[app] " + message);
            if (!silent)
            {
                MessageBox.Show(this, message, $"{descriptor.DisplayName} not found",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            return;
        }

        try
        {
            AppendLog($"[app] Launching {Path.GetFileName(model.Path)} ...");
            await _server.StartAsync(settings, model.Path);

            settings.LastModelPath = model.Path;
            if (!string.IsNullOrEmpty(_server.ResolvedExePath))
            {
                switch (descriptor.Kind)
                {
                    case EngineKind.Basalt:
                        settings.BasaltExePath = _server.ResolvedExePath;
                        break;
                    case EngineKind.LlamaCpp:
                        settings.LlamaExePath = _server.ResolvedExePath;
                        break;
                    case EngineKind.Strata:
                        settings.StrataExePath = _server.ResolvedExePath;
                        break;
                }
            }
            _settingsService.Save();
        }
        catch (Exception ex)
        {
            AppendLog("[app] " + ex.Message);
            if (!silent)
            {
                MessageBox.Show(this, ex.Message, $"Could not start {descriptor.DisplayName}",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            UpdateServerUi();
        }
    }

    /// <summary>
    /// Recomputes the automatic Max context / Max tokens budget from the current free
    /// VRAM/RAM and the selected model (dense Basalt models also may turn the drafter
    /// off). Runs when the model changes and right before Start. With
    /// <paramref name="clampOnly"/> (automatic context fallback retry) it only lowers an
    /// already-fitted value and never raises the just-lowered one.
    /// </summary>
    private bool AutoTuneLocalLaunch(AppSettings settings, string? modelPath, bool clampOnly = false)
    {
        var hardware = PcHardware.Detect();
        if (!hardware.IsKnown) return false;

        var catalogModel = string.IsNullOrWhiteSpace(modelPath)
            ? null
            : ModelCatalog.FindCatalogModel(settings.EngineKindValue, modelPath);
        var availability = PcHardware.DetectAvailability();
        var budget = EngineLaunchTuning.ComputeAutoBudget(hardware, availability, catalogModel);

        var context = clampOnly ? Math.Min(settings.ContextSize, budget.ContextSize) : budget.ContextSize;
        var tokens = clampOnly ? Math.Min(settings.MaxTokens, budget.MaxTokens) : budget.MaxTokens;
        var changed = settings.ContextSize != context || settings.MaxTokens != tokens;
        settings.ContextSize = context;
        settings.MaxTokens = tokens;
        if (changed) _settingsService.Save();

        AppendLog($"[app] Auto launch budget: max context {context:N0}, max tokens {tokens:N0} " +
                  $"({budget.Basis}; free {availability.FreeVramGb:0.#} GB VRAM / {availability.FreeRamGb:0.#} GB RAM" +
                  (budget.DisableBasaltDrafter ? ", drafter off" : "") + ").");
        return changed;
    }

    /// <summary>
    /// Captures engine-reported context/VRAM mismatches (Basalt's load planner) so the
    /// failed start can retry automatically at a context that fits the card.
    /// </summary>
    private void OnServerLog(string line)
    {
        if (EngineLaunchTuning.TryParseContextFitError(line, out var fitError))
        {
            _pendingContextFitError = fitError;
            // The process can exit before the async stdout/stderr lines are drained, so
            // retry from here too after a short delay (StateChanged may already be past).
            _ = RetryAfterContextErrorAsync();
        }
        AppendLog(line);
    }

    private async Task RetryAfterContextErrorAsync()
    {
        await Task.Delay(300);
        await Dispatcher.InvokeAsync(() =>
        {
            if (_server.State == ServerState.Failed) TryAutoRetryLowerContext();
        });
    }

    /// <summary>
    /// When the engine exits because the automatic max context does not fit in VRAM,
    /// lowers context/tokens to the next workable option and retries the launch
    /// automatically instead of leaving the model failing to load.
    /// </summary>
    private bool TryAutoRetryLowerContext()
    {
        if (_pendingContextFitError is not { } error) return false;
        _pendingContextFitError = null;

        var settings = _settingsService.Settings;
        if (settings.IsRemoteMode || ModelCombo.SelectedItem is not ModelItem model) return false;
        var displayName = EngineCatalog.Get(settings.EngineKindValue).DisplayName;

        if (_contextRetryCount >= 3)
        {
            AppendLog($"[app] {displayName} still could not load the model after lowering max context.");
            return false;
        }

        var suggestion = EngineLaunchTuning.SuggestLowerContext(error);
        if (suggestion <= 0)
        {
            AppendLog($"[app] {displayName} needs {error.NeededMiB:N0} MiB of VRAM for max context {error.RequestedContext:N0}, " +
                      $"but only {error.AvailableMiB:N0} MiB is available. Close other GPU apps or choose a smaller model.");
            return false;
        }
        if (suggestion >= settings.ContextSize) return false;

        _contextRetryCount++;
        var previousContext = settings.ContextSize;
        settings.ContextSize = suggestion;
        var suggestedTokens = SettingsService.SnapDownToSelectableMaxTokensOption(Math.Max(1024, suggestion / 2));
        if (settings.MaxTokens > suggestedTokens) settings.MaxTokens = suggestedTokens;
        _settingsService.Save();

        AppendLog($"[app] {displayName} could not fit max context {previousContext:N0} " +
                  $"(needs {error.NeededMiB:N0} MiB, {error.AvailableMiB:N0} MiB available). " +
                  $"Retrying {Path.GetFileName(model.Path)} with auto max context {settings.ContextSize:N0}.");
        _clampContextOnNextStart = true;
        _ = StartServerAsync(silent: true);
        return true;
    }

    private async Task StopServerAsync()
    {
        try
        {
            await _server.StopAsync();
        }
        catch (Exception ex)
        {
            AppendLog("[app] " + ex.Message);
        }
        finally
        {
            UpdateServerUi();
        }
    }

    /// <summary>
    /// The port shown in Settings: the running engine's actual port when a server is
    /// up (auto-detected), else the engine default.
    /// </summary>
    private int EffectivePort(AppSettings settings) =>
        _server.State is ServerState.Running or ServerState.Starting && _server.Port > 0
            ? _server.Port
            : EngineCatalog.Get(settings.EngineKindValue).DefaultPort;

    private void UpdateServerUi()
    {
        FlushLogSummary();

        PortBox.Text = EffectivePort(_settingsService.Settings).ToString(CultureInfo.InvariantCulture);

        var remoteSettings = _settingsService.Settings;
        if (remoteSettings.IsRemoteMode)
        {
            var reason = ChatTargetResolver.UnavailableReason(remoteSettings, localRunning: true);
            var host = "";
            try { host = new Uri(ChatTargetResolver.Resolve(remoteSettings, 0, "").BaseUrl).Host; } catch { /* keep empty */ }
            StatusText.Text = reason is null ? "Remote API" : "Remote not ready";
            StatusDot.Fill = (Brush)FindResource(reason is null ? "SuccessBrush" : "WarningBrush");
            ServerDetailText.Text = reason ?? $"{remoteSettings.RemoteProvider} · {(host.Length > 0 ? host : "remote")} · {remoteSettings.RemoteModel}";
            _chatController.Subtitle = reason is null
                ? "Send a message to start chatting."
                : "Remote mode is selected, but this profile is incomplete.";
            ToggleBtn.Visibility = Visibility.Collapsed;
            (System.Windows.Application.Current as App)?.Tray?.SetRemoteMode(true);
            UpdateEngineSettingsLock();
            return;
        }

        ToggleBtn.Visibility = Visibility.Visible;
        (System.Windows.Application.Current as App)?.Tray?.SetRemoteMode(false);

        if (!HasEngineInstalled)
        {
            StatusText.Text = "No AI engine found";
            StatusDot.Fill = (Brush)FindResource("DangerBrush");
            ServerDetailText.Text = "Install a local AI engine, see AI in the ☰ menu";
            _chatController.Subtitle = "No AI engine installed";
            ToggleBtn.Content = "Start";
            ToggleBtn.Style = (Style)FindResource("AccentButton");
            ToggleBtn.IsEnabled = false;
            UpdateEngineSettingsLock();
            return;
        }

        var settings = _settingsService.Settings;

        var state = _server.State;
        StatusText.Text = state switch
        {
            ServerState.Running => "Running",
            ServerState.Starting => "Starting…",
            ServerState.Failed => "Error",
            _ => "Stopped"
        };

        StatusDot.Fill = (Brush)FindResource(state switch
        {
            ServerState.Running => "SuccessBrush",
            ServerState.Starting => "WarningBrush",
            ServerState.Failed => "DangerBrush",
            _ => "MutedBrush"
        });

        var modelName = ModelCombo.SelectedItem is ModelItem item
            ? Path.GetFileNameWithoutExtension(item.Path)
            : "";

        ServerDetailText.Text = state switch
        {
            ServerState.Running => $"{modelName} · http://127.0.0.1:{(_server.Port > 0 ? _server.Port : settings.Port)}",
            ServerState.Starting => _server.LoadPercent is int pct
                ? $"Loading model… {pct}%"
                : (string.IsNullOrEmpty(modelName) ? "Loading model…" : $"Loading {modelName}…"),
            ServerState.Failed => _server.LastError ?? "Server failed to start",
            _ => string.IsNullOrEmpty(modelName) ? "No model selected" : modelName
        };

        // Same state messages as the chat hints and the network chat page.
        _chatController.Subtitle = state switch
        {
            ServerState.Running => "Send a message to start chatting.",
            ServerState.Starting => "Server starting, please wait...",
            _ => "Begin service to start chatting."
        };

        var isUp = state is ServerState.Running or ServerState.Starting;
        ToggleBtn.Content = isUp ? "Stop" : "Start";
        ToggleBtn.Style = (Style)FindResource(isUp ? "BaseButton" : "AccentButton");
        var canStart = CanStartLocalServer();
        ToggleBtn.IsEnabled = canStart;
        ToggleBtn.ToolTip = isUp || canStart
            ? null
            : "Select a model first (use Download in Models & Connection in the AI panel).";
        UpdateEngineSettingsLock();
    }

    /// <summary>
    /// True when the local Start control is usable: the server is already up (Stop)
    /// or a model is selected. Without a valid model the Start button is simply
    /// disabled instead of warning on click.
    /// </summary>
    private bool CanStartLocalServer()
    {
        if (_server.State is ServerState.Running or ServerState.Starting) return true;
        return HasEngineInstalled && ModelCombo.SelectedItem is ModelItem;
    }

    // ---------------------------------------------------------------------
    // Network chat (LAN page served while the app is open; chat needs the engine)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Model name for chat requests. Safe to call from any thread: the network chat
    /// server asks from socket-handler threads, and ModelCombo (a DispatcherObject)
    /// throws when touched off the UI thread.
    /// </summary>
    private string GetModelNameForChat()
    {
        string Compute()
        {
            var currentSettings = _settingsService.Settings;
            if (currentSettings.IsRemoteMode)
            {
                return string.IsNullOrWhiteSpace(currentSettings.RemoteModel) ? "local" : currentSettings.RemoteModel;
            }
            return ModelCombo.SelectedItem is ModelItem selectedModel
                ? EngineCatalog.Get(currentSettings.EngineKindValue).ModelNameForChat(selectedModel.Path)
                : "local";
        }

        return ModelCombo.Dispatcher.CheckAccess() ? Compute() : ModelCombo.Dispatcher.Invoke(Compute);
    }

    /// <summary>
    /// Keeps the browser page served whenever network chat is enabled (the page itself
    /// shows the shared state messages and refuses chat while the AI server is
    /// stopped/starting, then reconnects automatically once the server starts again).
    /// </summary>
    private void UpdateWebChatServer()
    {
        var settings = _settingsService.Settings;
        if ((settings.WebChatEnabled || settings.ExternalApiEnabled) && settings.WebChatUseHttps) EnsureLocalCaTrustedOnce();

        if (settings.WebChatEnabled || settings.ExternalApiEnabled)
        {
            if (!_webChat.TryStart(settings.WebChatPort, out var error))
            {
                AppendLog("[app] " + error);
            }
        }
        else
        {
            _webChat.Stop();
        }

        UpdateWebChatUi();
    }

    private bool _localCaTrustChecked;

    /// <summary>
    /// Best-effort one-time trust of the local HTTPS CA in this user's Root store so
    /// browsers on this PC open network chat without a certificate warning. Other
    /// devices can trust the same CA from the page's /ca.cer link.
    /// </summary>
    private void EnsureLocalCaTrustedOnce()
    {
        if (_localCaTrustChecked) return;
        _localCaTrustChecked = true;
        try
        {
            var authority = LocalCertificateAuthority.Default;
            if (authority.IsTrustedForCurrentUser()) return;
            if (authority.EnsureTrustedForCurrentUser(out var error))
            {
                AppendLog($"[app] Trusted network chat local CA in the current user's certificate store ({authority.AuthorityThumbprint}).");
            }
            else
            {
                AppendLog("[app] Could not automatically trust the network chat local CA: " + error +
                          " Open the /ca.cer link from the network chat page to trust it manually.");
            }
        }
        catch (Exception ex)
        {
            AppendLog("[app] Could not install the network chat local CA: " + ex.Message);
        }
    }

    private void UpdateWebChatUi()
    {
        var settings = _settingsService.Settings;
        AllowFirewallBtn.IsEnabled = true;

        var url = _webChat.IsRunning ? _webChat.Url : null;
        ExternalApiUrlText.Text = url is null ? "Server not running" : url + "/v1";

        var tokenSet = !string.IsNullOrWhiteSpace(settings.LocalApiToken);
        ExternalApiStatusText.Text = $"Model: {GetModelNameForChat()} · API key: " +
            (tokenSet ? "set" : "not set (anyone on the LAN can connect)");

        var parts = new List<string>();
        if (url is not null && settings.WebChatEnabled) parts.Add("Network chat: " + url);
        if (url is not null && settings.ExternalApiEnabled) parts.Add("External API: " + url + "/v1");
        WebChatText.Text = string.Join(" · ", parts);
        WebChatText.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// One-time elevated helper: adds a Windows Firewall inbound rule for the network-chat
    /// port on Domain/Private networks, restricted to the local subnet. Needed because
    /// Windows Firewall blocks unsolicited inbound connections to a newly listening app
    /// by default (which is why the page works on this PC but not from other devices).
    /// </summary>
    private void AllowFirewall_Click(object sender, RoutedEventArgs e)
    {
        var port = _settingsService.Settings.WebChatPort;
        var command =
            "Get-NetFirewallRule -DisplayName 'LocalAiServer Network Chat' -ErrorAction SilentlyContinue | Remove-NetFirewallRule; " +
            $"New-NetFirewallRule -DisplayName 'LocalAiServer Network Chat' -Direction Inbound -Action Allow -Protocol TCP -LocalPort {port} -RemoteAddress LocalSubnet -Profile Domain,Private | Out-Null";

        try
        {
            StartElevatedPowerShell(command);
            AppendLog($"[app] Requested a Windows Firewall rule for network chat port {port} (approve the admin prompt). " +
                      "Other devices on this network should then reach the network chat page.");
        }
        catch (Exception ex)
        {
            AppendLog("[app] Could not request the firewall rule: " + ex.Message +
                      " (if you cancelled the admin prompt, run again or add the rule manually).");
        }
    }

    /// <summary>Starts an elevated (UAC) PowerShell running <paramref name="command"/>; throws if the user cancels the admin prompt.</summary>
    private static void StartElevatedPowerShell(string command)
    {
        var startInfo = new ProcessStartInfo("powershell")
        {
            UseShellExecute = true,
            Verb = "runas" // triggers the UAC admin prompt
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);
        Process.Start(startInfo);
    }

    /// <summary>
    /// Best-effort removal of every Windows Firewall permission granted to this
    /// app: the named network-chat rule added by <see cref="AllowFirewall_Click"/>
    /// and the program rules Windows itself created for LocalAiServer.exe when
    /// the user allowed the app through its firewall prompt (one per profile,
    /// easily a pile over time). Runs elevated like the add helper; the caller
    /// logs the outcome. Matching by program leaf name also catches rules left
    /// behind by an older exe location (Debug vs Release builds).
    /// </summary>
    private void RemoveAppFirewallRulesElevated()
    {
        var exe = Environment.ProcessPath ?? "";
        var exeLiteral = "'" + exe.Replace("'", "''") + "'";
        var command =
            "Get-NetFirewallRule -DisplayName 'LocalAiServer Network Chat','Local AI Server' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue; " +
            "Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue | " +
            $"Where-Object {{ $_.Program -eq {exeLiteral} -or $_.Program -like '*\\LocalAiServer.exe' }} | " +
            "Get-NetFirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue";

        StartElevatedPowerShell(command);
    }

    private void WebChatText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var url = _webChat.Url;
        if (url is null) return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"[app] Could not open {url}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------------
    // Models / settings
    // ---------------------------------------------------------------------

    private async Task RefreshModelsAsync()
    {
        try
        {
            var generation = ++_refreshModelsGeneration;
            UpdateEngineAvailabilityUi();
            UpdateServerUi();

            // The Local Engine card always shows the locally detected models, even while
            // the Remote API source is active (remote models live in RemoteModelCombo).
            var settings = _settingsService.Settings;
            var descriptor = EngineCatalog.Get(settings.EngineKindValue);
            var items = new List<ModelItem>();

            NoModelsHint.Text = descriptor.Kind switch
            {
                EngineKind.LlamaCpp =>
                    "No .gguf models found. Drop GGUF model files into the models folder or change the folder in Settings.",
                EngineKind.Strata =>
                    "No .gguf models found for Strata. Drop GGUF model files into the models folder or change the folder in Settings.",
                _ =>
                    "No .basalt models found. Drop Basalt model files (.basalt) into the models folder or change the folder in Settings."
            };

            if (Directory.Exists(settings.ModelsFolder))
            {
                var hardware = PcHardware.Detect();
                try
                {
                    foreach (var file in EnumerateModelFiles(settings.ModelsFolder, descriptor.ModelExtension))
                    {
                        var name = Path.GetFileName(file);

                        if (!ModelCatalog.IsUsableModelFile(descriptor.Kind, file))
                        {
                            AppendLog("[app] Ignoring incomplete or unusable model file: " + file);
                            continue;
                        }

                        var catalogModel = ModelCatalog.FindCatalogModel(descriptor.Kind, file);
                        if (catalogModel is not null &&
                            !ModelCatalog.FitsMemory(catalogModel, hardware.RamGb, hardware.VramGb))
                        {
                            AppendLog("[app] Ignoring model that does not fit this PC: " + file);
                            continue;
                        }

                        if (descriptor.ModelExtension.Equals("gguf", StringComparison.OrdinalIgnoreCase))
                        {
                            if (name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)) continue;
                            if (descriptor.Kind == EngineKind.Strata &&
                                name.StartsWith("dflash", StringComparison.OrdinalIgnoreCase)) continue;

                            var splitPart = SplitPartRegex.Match(name);
                            if (splitPart.Success && splitPart.Groups[1].Value != "00001") continue;
                        }

                        long size = 0;
                        try { size = new FileInfo(file).Length; } catch { /* ignore */ }

                        items.Add(new ModelItem
                        {
                            Path = file,
                            Display = $"{name}  ({FormatSize(size)})"
                        });
                    }
                }
                catch (Exception ex)
                {
                    AppendLog("[app] Model scan failed: " + ex.Message);
                }
            }

            items = items
                .OrderBy(i => i.Display, StringComparer.OrdinalIgnoreCase)
                .ToList();

            ModelCombo.ItemsSource = items;

            var selected = items.FirstOrDefault(i =>
                               string.Equals(i.Path, settings.LastModelPath, StringComparison.OrdinalIgnoreCase))
                           ?? items.FirstOrDefault();

            _suppressAutoLoad = true;
            try
            {
                ModelCombo.SelectedItem = selected;
            }
            finally
            {
                _suppressAutoLoad = false;
            }

            NoModelsHintBorder.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateModelPlaceholder();

            UpdateServerUi();
            UpdateNoModelBanner();
        }
        catch (Exception ex)
        {
            AppendLog("[app] Could not refresh the model list: " + ex.Message);
        }
    }

    private void ModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateWebChatUi();
        UpdateModelPlaceholder();
        UpdateNoModelBanner();

        if (ModelCombo.SelectedItem is not ModelItem item) return;

        var settings = _settingsService.Settings;
        var modelChanged = !string.Equals(settings.LastModelPath, item.Path, StringComparison.OrdinalIgnoreCase);

        settings.LastModelPath = item.Path;
        _settingsService.Save();
        // Max context / max tokens are automatic: recalculate for the newly selected model.
        AutoTuneLocalLaunch(settings, item.Path);
        UpdateServerUi();

        // Picking another model while the server is up loads it right away - no terminal needed.
        if (!settings.IsRemoteMode &&
            !_suppressAutoLoad && modelChanged && _server.State is ServerState.Running or ServerState.Starting)
        {
            _ = ReloadModelAsync(item.Path);
        }
    }

    private async Task ReloadModelAsync(string modelPath)
    {
        AppendLog($"[app] Loading {Path.GetFileName(modelPath)} ...");
        await StopServerAsync();
        await StartServerAsync(silent: true);
    }

    private void UpdateModelPlaceholder()
    {
        ModelPlaceholder.Visibility = ModelCombo.SelectedItem is null && ModelCombo.Items.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Lists .basalt model files under the models folder, skipping engine internals like .venv.</summary>
    private static IEnumerable<string> EnumerateModelFiles(string root, string extension)
    {
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] files;
            string[] subdirs;
            try
            {
                files = Directory.GetFiles(dir, "*." + extension);
                subdirs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            foreach (var subdir in subdirs)
            {
                var name = Path.GetFileName(subdir);
                if (name.Equals(".venv", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                pending.Push(subdir);
            }
        }
    }

    /// <summary>
    /// Download button in the Local Engine card: refreshes model detection, then opens
    /// the model browser for the selected engine (Basalt/llama.cpp), where "Recommended"
    /// shortlists the model that best fits this PC's RAM/VRAM and the selected model is
    /// downloaded into the Models folder. A successfully downloaded model is selected in
    /// the model picker afterwards (which reloads it if the server is running).
    /// </summary>
    private async void DownloadModels_Click(object sender, RoutedEventArgs e)
    {
        var settings = _settingsService.Settings;

        // Clicking Download refreshes model detection as well as opening the download page.
        await RefreshModelsAsync();

        var kind = EngineCombo.SelectedItem is EngineChoice { Kind: { } selectedKind }
            ? selectedKind
            : settings.EngineKindValue;
        var descriptor = EngineCatalog.Get(kind);

        if (_cachedSpecs is null && !_pcSpecsLoaded)
            await LoadPcSpecsAsync();
        var waitedMs = 0;
        while (_cachedSpecs is null && _pcSpecsLoading && waitedMs < 10000)
        {
            await Task.Delay(100);
            waitedMs += 100;
        }

        var specs = _cachedSpecs ?? new List<(string Label, string Value)>();
        var (ramGb, vramGb, _) = ParsePcMemoryGb(specs);

        var dialog = new ModelDownloadWindow(
            kind,
            descriptor.DisplayName,
            settings.ModelsFolder,
            ramGb,
            vramGb,
            _modelDownloader)
        {
            Owner = this
        };
        dialog.ShowDialog();

        if (dialog.DownloadedModel is not { } downloaded) return;

        var message = $"Downloaded {downloaded.Name} ({downloaded.SizeText}) into {settings.ModelsFolder}.";
        ModelDownloadStatusText.Text = message;
        ModelDownloadStatusText.Visibility = Visibility.Visible;
        AppendLog("[models] " + message);

        await RefreshModelsAsync();
        var items = (ModelCombo.ItemsSource as IEnumerable<ModelItem>)?.ToList() ?? new List<ModelItem>();
        var fileName = dialog.DownloadedPaths
            .Select(Path.GetFileName)
            .FirstOrDefault(name => name is not null &&
                (name.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)))
            ?? Path.GetFileName(dialog.DownloadedPaths.FirstOrDefault() ?? "");
        var match = items.FirstOrDefault(i =>
            string.Equals(Path.GetFileName(i.Path), fileName, StringComparison.OrdinalIgnoreCase));

        if (match is not null) ModelCombo.SelectedItem = match;
    }

    private void OpenModelsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = _settingsService.Settings.ModelsFolder;
            if (string.IsNullOrWhiteSpace(folder)) return;

            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _chatController.AddSystemMessage("Could not open the models folder: " + ex.Message);
        }
    }

    /// <summary>
    /// Layout modes. When the window is wide enough the menu keeps its fixed sidebar width
    /// and a content panel fills the space to its left, in portrait as well as landscape
    /// (the example's 866×1113 portrait window uses exactly this). Narrower windows fall
    /// back to full-width pages so the content stays readable, with the tab-header ✕ returning to the menu.
    /// </summary>
    private void UpdatePanelWidths()
    {
        var clientWidth = ClientWidth;
        if (clientWidth <= 0) return;

        var sideBySide = IsSideBySideLayout;
        var menuWidth = sideBySide ? MenuSidebarWidth : clientWidth;
        // While the menu's width is animating, let the animation own MenuPanel.Width and
        // lay the content panels out against the logical target width instead of the
        // intermediate animated value.
        if (!_menuAnimating)
        {
            MenuPanel.Width = menuWidth;
        }

        if (sideBySide)
        {
            // Fill everything left of the menu instead of a fixed 560px overlay,
            // so wide windows never leave a strip of the chat visible behind the page.
            _sidePanelWidth = Math.Max(0, clientWidth - menuWidth);
            var menuOffset = new Thickness(0, 0, menuWidth, 0);
            SettingsPanel.Margin = menuOffset;
            AboutPanel.Margin = menuOffset;
            StatusPanel.Margin = menuOffset;
            AiPanel.Margin = menuOffset;
        }
        else
        {
            _sidePanelWidth = clientWidth;
            SettingsPanel.Margin = new Thickness(0);
            AboutPanel.Margin = new Thickness(0);
            StatusPanel.Margin = new Thickness(0);
            AiPanel.Margin = new Thickness(0);
        }

        SettingsPanel.Width = _sidePanelWidth;
        AboutPanel.Width = _sidePanelWidth;
        StatusPanel.Width = _sidePanelWidth;
        AiPanel.Width = _sidePanelWidth;
    }

    private void ShowSettingsPanel()
    {
        // Switching tabs: contract the currently open tab first, then expand this
        // one once it has finished (ShowPendingPanel). In narrow/full-width layout
        // the open tab covers the menu, so tab clicks cannot happen here -- the
        // tab ✕ contract + tab click expand sequence is already sequential there.
        if (_activeMenuPage == MenuPage.About)
        {
            _pendingMenuPage = MenuPage.Settings;
            HideAboutPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        if (_activeMenuPage == MenuPage.Status)
        {
            _pendingMenuPage = MenuPage.Settings;
            HideStatusPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        if (_activeMenuPage == MenuPage.Ai)
        {
            _pendingMenuPage = MenuPage.Settings;
            HideAiPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        CancelPendingPanelShow();

        HideAboutPanel(animate: false);
        HideStatusPanel(animate: false);
        HideAiPanel(animate: false);
        LoadSettingsIntoPanel();

        _activeMenuPage = MenuPage.Settings;
        UpdatePanelWidths();

        // Opens anchored to the menu's left edge and expands leftwards.
        ShowMenuPanelIfHidden();
        SettingsPanel.Visibility = Visibility.Visible;
        var showAnimation = new DoubleAnimation(0, _sidePanelWidth, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        // Detach on completion: a held animation value would mask later Width
        // assignments, so the panel would stay frozen at its open-time width.
        showAnimation.Completed += (_, _) =>
        {
            SettingsPanel.BeginAnimation(WidthProperty, null);
            SettingsPanel.Width = _sidePanelWidth;
        };
        SettingsPanel.BeginAnimation(WidthProperty, showAnimation);
        UpdateMenuButtonState();
        UpdateMenuTabStates();
    }

    private void HideSettingsPanel(bool animate = true, Action? onHidden = null)
    {
        // Leaving the panel mid-capture must not leave the hotkey suspended.
        if (_capturingHotkey)
        {
            _capturingHotkey = false;
            _hotkey?.Resume();
        }

        if (_activeMenuPage == MenuPage.Settings)
        {
            _activeMenuPage = MenuPage.None;
            UpdateMenuTabStates();
        }

        if (SettingsPanel.Visibility != Visibility.Visible)
        {
            onHidden?.Invoke();
            return;
        }

        if (!animate)
        {
            SettingsPanel.BeginAnimation(WidthProperty, null);
            SettingsPanel.Width = _sidePanelWidth;
            SettingsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var animation = new DoubleAnimation(SettingsPanel.ActualWidth, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        animation.Completed += (_, _) =>
        {
            SettingsPanel.Visibility = Visibility.Collapsed;
            SettingsPanel.BeginAnimation(WidthProperty, null);
            SettingsPanel.Width = _sidePanelWidth;
            onHidden?.Invoke();
        };
        SettingsPanel.BeginAnimation(WidthProperty, animation);
    }

    private void ShowAboutPanel()
    {
        // Switching tabs: contract the currently open tab first (see ShowSettingsPanel).
        if (_activeMenuPage == MenuPage.Settings)
        {
            _pendingMenuPage = MenuPage.About;
            HideSettingsPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        if (_activeMenuPage == MenuPage.Status)
        {
            _pendingMenuPage = MenuPage.About;
            HideStatusPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        if (_activeMenuPage == MenuPage.Ai)
        {
            _pendingMenuPage = MenuPage.About;
            HideAiPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        CancelPendingPanelShow();

        HideSettingsPanel(animate: false);
        HideStatusPanel(animate: false);
        HideAiPanel(animate: false);

        _activeMenuPage = MenuPage.About;
        UpdatePanelWidths();

        // Opens anchored to the menu's left edge and expands leftwards, like Settings.
        ShowMenuPanelIfHidden();
        AboutPanel.Visibility = Visibility.Visible;
        var showAnimation = new DoubleAnimation(0, _sidePanelWidth, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        // Detach on completion: a held animation value would mask later Width
        // assignments, so the panel would stay frozen at its open-time width.
        showAnimation.Completed += (_, _) =>
        {
            AboutPanel.BeginAnimation(WidthProperty, null);
            AboutPanel.Width = _sidePanelWidth;
        };
        AboutPanel.BeginAnimation(WidthProperty, showAnimation);
        UpdateMenuButtonState();
        UpdateMenuTabStates();
    }

    private async Task LoadPcSpecsAsync()
    {
        if (_pcSpecsLoading) return;
        _pcSpecsLoading = true;
        ForEachStatusView(view => view.SetPcSpecsLoading());

        try
        {
            var specs = await PcTools.KeySpecsAsync(_settingsService.Settings.ModelsFolder);
            _cachedSpecs = specs;

            ForEachStatusView(view => view.ShowPcSpecs(specs));
            _pcSpecsLoaded = true;
        }
        catch (Exception ex)
        {
            ForEachStatusView(view => view.SetPcSpecsError(ex.Message));
        }
        finally
        {
            _pcSpecsLoading = false;
        }
    }

    /// <summary>System RAM and discrete-GPU VRAM (GiB) parsed from the cached PC specs; 0 when unknown.</summary>
    private static (double RamGb, double VramGb, bool HasGpu) ParsePcMemoryGb(
        List<(string Label, string Value)> specs)
    {
        double ramGb = 0;
        double vramGb = 0;
        var hasGpu = false;

        foreach (var (label, value) in specs)
        {
            if (string.Equals(label, "RAM", StringComparison.OrdinalIgnoreCase) &&
                TryParseGb(value, requireVramLabel: false, out var ram))
            {
                ramGb = ram;
            }
            else if (string.Equals(label, "GPU", StringComparison.OrdinalIgnoreCase))
            {
                hasGpu = true;
                if (TryParseGb(value, requireVramLabel: true, out var vram) && vram > vramGb)
                {
                    vramGb = vram;
                }
            }
        }

        return (ramGb, vramGb, hasGpu);
    }

    private static bool TryParseGb(string text, bool requireVramLabel, out double gb)
    {
        gb = 0;
        var pattern = requireVramLabel
            ? @"([\d]+(?:[.,][\d]+)?)\s*GB\s*VRAM"
            : @"([\d]+(?:[.,][\d]+)?)\s*GB";
        var match = Regex.Match(text ?? "", pattern, RegexOptions.IgnoreCase);
        if (!match.Success) return false;
        var raw = match.Groups[1].Value;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out gb) ||
               double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out gb);
    }

    private void HideAboutPanel(bool animate = true, Action? onHidden = null)
    {
        if (_activeMenuPage == MenuPage.About)
        {
            _activeMenuPage = MenuPage.None;
            UpdateMenuTabStates();
        }

        if (AboutPanel.Visibility != Visibility.Visible)
        {
            onHidden?.Invoke();
            return;
        }

        if (!animate)
        {
            AboutPanel.BeginAnimation(WidthProperty, null);
            AboutPanel.Width = _sidePanelWidth;
            AboutPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var animation = new DoubleAnimation(AboutPanel.ActualWidth, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        animation.Completed += (_, _) =>
        {
            AboutPanel.Visibility = Visibility.Collapsed;
            AboutPanel.BeginAnimation(WidthProperty, null);
            AboutPanel.Width = _sidePanelWidth;
            onHidden?.Invoke();
        };
        AboutPanel.BeginAnimation(WidthProperty, animation);
    }

    private void ShowStatusPanel()
    {
        // Switching tabs: contract the currently open tab first (see ShowSettingsPanel).
        if (_activeMenuPage == MenuPage.Settings)
        {
            _pendingMenuPage = MenuPage.Status;
            HideSettingsPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        if (_activeMenuPage == MenuPage.About)
        {
            _pendingMenuPage = MenuPage.Status;
            HideAboutPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        if (_activeMenuPage == MenuPage.Ai)
        {
            _pendingMenuPage = MenuPage.Status;
            HideAiPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        CancelPendingPanelShow();

        // If the pop-out is showing, bring the shared Status view back to the docked tab.
        if (_statusWindow is { IsVisible: true }) _statusWindow.HideStatus();
        if (!ReferenceEquals(StatusPanel.Child, _statusView)) AttachStatusViewToPanel();

        HideSettingsPanel(animate: false);
        HideAboutPanel(animate: false);
        HideAiPanel(animate: false);

        _activeMenuPage = MenuPage.Status;
        UpdatePanelWidths();

        // Opens anchored to the menu's left edge and expands leftwards, like Settings.
        ShowMenuPanelIfHidden();
        FlushPendingLog();
        _statusView.SetLogText(_logText);
        StatusPanel.Visibility = Visibility.Visible;
        var showAnimation = new DoubleAnimation(0, _sidePanelWidth, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        showAnimation.Completed += (_, _) =>
        {
            StatusPanel.BeginAnimation(WidthProperty, null);
            StatusPanel.Width = _sidePanelWidth;
        };
        StatusPanel.BeginAnimation(WidthProperty, showAnimation);
        UpdateMenuButtonState();
        UpdateMenuTabStates();
        _statusView.SetActive(true);

        // PC specs (shown in Status → PC ENVIRONMENT) are read once per run, then cached.
        if (!_pcSpecsLoaded && !_pcSpecsLoading) _ = LoadPcSpecsAsync();
    }

    private void HideStatusPanel(bool animate = true, Action? onHidden = null)
    {
        if (_activeMenuPage == MenuPage.Status)
        {
            _activeMenuPage = MenuPage.None;
            UpdateMenuTabStates();
        }

        if (StatusPanel.Visibility != Visibility.Visible)
        {
            onHidden?.Invoke();
            return;
        }
        _statusView.SetActive(false);

        if (!animate)
        {
            StatusPanel.BeginAnimation(WidthProperty, null);
            StatusPanel.Width = _sidePanelWidth;
            StatusPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var animation = new DoubleAnimation(StatusPanel.ActualWidth, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        animation.Completed += (_, _) =>
        {
            StatusPanel.Visibility = Visibility.Collapsed;
            StatusPanel.BeginAnimation(WidthProperty, null);
            StatusPanel.Width = _sidePanelWidth;
            onHidden?.Invoke();
        };
        StatusPanel.BeginAnimation(WidthProperty, animation);
    }

    private void ShowAiPanel(bool scrollToInstall = false)
    {
        // Switching tabs: contract the currently open tab first (see ShowSettingsPanel).
        if (_activeMenuPage == MenuPage.Settings)
        {
            _pendingMenuPage = MenuPage.Ai;
            _pendingScrollToInstall = scrollToInstall;
            HideSettingsPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        if (_activeMenuPage == MenuPage.Status)
        {
            _pendingMenuPage = MenuPage.Ai;
            _pendingScrollToInstall = scrollToInstall;
            HideStatusPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        if (_activeMenuPage == MenuPage.About)
        {
            _pendingMenuPage = MenuPage.Ai;
            _pendingScrollToInstall = scrollToInstall;
            HideAboutPanel(animate: true, onHidden: ShowPendingPanel);
            return;
        }
        CancelPendingPanelShow();

        HideSettingsPanel(animate: false);
        HideStatusPanel(animate: false);
        HideAboutPanel(animate: false);
        LoadSettingsIntoPanel();
        RefreshEngineInstallUi();

        _activeMenuPage = MenuPage.Ai;
        UpdatePanelWidths();

        // Opens anchored to the menu's left edge and expands leftwards, like Settings.
        ShowMenuPanelIfHidden();
        AiPanel.Visibility = Visibility.Visible;
        var showAnimation = new DoubleAnimation(0, _sidePanelWidth, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        showAnimation.Completed += (_, _) =>
        {
            AiPanel.BeginAnimation(WidthProperty, null);
            AiPanel.Width = _sidePanelWidth;
        };
        AiPanel.BeginAnimation(WidthProperty, showAnimation);
        UpdateMenuButtonState();
        UpdateMenuTabStates();

        if (scrollToInstall)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => LocalEngineCard.BringIntoView()));
        }
    }

    private void HideAiPanel(bool animate = true, Action? onHidden = null)
    {
        if (_activeMenuPage == MenuPage.Ai)
        {
            _activeMenuPage = MenuPage.None;
            UpdateMenuTabStates();
        }

        if (AiPanel.Visibility != Visibility.Visible)
        {
            onHidden?.Invoke();
            return;
        }

        if (!animate)
        {
            AiPanel.BeginAnimation(WidthProperty, null);
            AiPanel.Width = _sidePanelWidth;
            AiPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var animation = new DoubleAnimation(AiPanel.ActualWidth, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        animation.Completed += (_, _) =>
        {
            AiPanel.Visibility = Visibility.Collapsed;
            AiPanel.BeginAnimation(WidthProperty, null);
            AiPanel.Width = _sidePanelWidth;
            onHidden?.Invoke();
        };
        AiPanel.BeginAnimation(WidthProperty, animation);
    }

    /// <summary>Applies an action to the shared Status view (identical in the docked tab and the pop-out).</summary>
    private void ForEachStatusView(Action<StatusView> action) => action(_statusView);

    /// <summary>Re-docks the shared StatusView after the pop-out window closes/hides.</summary>
    private void AttachStatusViewToPanel()
    {
        _statusView.ShowHeader = true;
        if (!ReferenceEquals(StatusPanel.Child, _statusView))
        {
            StatusPanel.Child = _statusView;
        }
    }

    /// <summary>
    /// Opens (or reactivates) the Status pop-out window. It hosts the same single
    /// <see cref="StatusView"/> instance as the docked Status tab (moved between the
    /// main window panel and the pop-out), so both are always exactly the same: one
    /// layout, one refresh, one server log. Opening it closes the main window's menu
    /// (and the docked Status panel) behind it.
    /// </summary>
    private void OpenStatusWindow()
    {
        if (_statusWindow is null)
        {
            _statusWindow = new StatusWindow();
            _statusWindow.ViewReleased += AttachStatusViewToPanel;
        }

        // Drain queued lines first, then seed the shared view's log before showing it.
        FlushPendingLog();
        _statusView.SetLogText(_logText);

        // Popping out takes over from the docked panel: close the main window's menu
        // (and with it the docked Status panel) behind the pop-out.
        CloseMenuAndSettings();

        // The docked panel owns the view until now: detach it before hosting in the window.
        if (ReferenceEquals(StatusPanel.Child, _statusView)) StatusPanel.Child = null;
        _statusWindow.ShowStatus(_statusView);

        if (!_pcSpecsLoaded && !_pcSpecsLoading) _ = LoadPcSpecsAsync();
    }

    private void OpenInstallGuide_Click(object sender, RoutedEventArgs e) => ShowAiPanel(scrollToInstall: true);

    /// <summary>
    /// Reflects whether the engine selected in the AI engine dropdown is installed on
    /// this PC. The button next to the dropdown offers Install when the selected engine
    /// is missing and Uninstall when it is installed.
    /// </summary>
    private void RefreshEngineInstallUi()
    {
        var settings = _settingsService.Settings;
        var hardware = PcHardware.Detect();
        var strataPath = StrataLocator.FindStrata(settings.EnginesFolder, settings.StrataExePath);
        if (strataPath is not null &&
            !string.Equals(strataPath, settings.StrataExePath, StringComparison.OrdinalIgnoreCase))
        {
            settings.StrataExePath = strataPath;
            _settingsService.Save();
        }

        var selectedKind = EngineCombo.SelectedItem is EngineChoice { Kind: { } kind }
            ? kind
            : settings.EngineKindValue;
        var engine = ToInstallableEngine(selectedKind);
        var installed = IsEngineInstalled(engine, settings);
        SetInstallButton(EngineInstallButton, engine, installed);

        var name = EngineInstallCatalog.DisplayName(engine);
        var issue = engine == InstallableEngine.Basalt
            ? EngineInstallService.CheckBasaltCompatibility(hardware)
            : null;
        EngineInstallButton.ToolTip = issue
            ?? (installed
                ? $"Uninstall {name} from the Engines folder."
                : $"Install {name} into the Engines folder.");
    }

    private static InstallableEngine ToInstallableEngine(EngineKind kind) => kind switch
    {
        EngineKind.LlamaCpp => InstallableEngine.LlamaCpp,
        EngineKind.Strata => InstallableEngine.Strata,
        _ => InstallableEngine.Basalt
    };

    private static EngineKind ToEngineKind(InstallableEngine engine) => engine switch
    {
        InstallableEngine.LlamaCpp => EngineKind.LlamaCpp,
        InstallableEngine.Strata => EngineKind.Strata,
        _ => EngineKind.Basalt
    };

    private static bool IsEngineInstalled(InstallableEngine engine, AppSettings settings) => engine switch
    {
        InstallableEngine.Basalt => FindEngineExecutable(EngineKind.Basalt, settings) is not null,
        InstallableEngine.LlamaCpp => FindEngineExecutable(EngineKind.LlamaCpp, settings) is not null,
        InstallableEngine.Strata => StrataLocator.FindStrata(settings.EnginesFolder, settings.StrataExePath) is not null,
        _ => false
    };

    private static string? FindEngineExecutable(EngineKind kind, AppSettings settings)
    {
        try
        {
            return EngineCatalog.Get(kind).FindExecutable(settings);
        }
        catch
        {
            return null;
        }
    }

    private void SetInstallButton(Button button, InstallableEngine engine, bool installed)
    {
        var busy = _engineOperationInProgress && _busyEngine == engine;
        if (busy && !_busyEngineUninstalling)
        {
            // A running engine download behaves like the model Download button: Stop
            // interrupts the operation and removes unfinished files.
            button.Content = _engineInstallStopping ? "Stopping..." : "Stop";
            button.IsEnabled = !_engineInstallStopping;
            if (TryFindResource("BaseButton") is Style stopStyle) button.Style = stopStyle;
            return;
        }

        button.Content = busy
            ? "Uninstalling..."
            : installed ? "Uninstall" : "Install";
        button.IsEnabled = !_engineOperationInProgress;

        // Installed engines offer a neutral Uninstall action; Install keeps the accent.
        var styleKey = installed ? "BaseButton" : "AccentButton";
        if (TryFindResource(styleKey) is Style style) button.Style = style;
    }

    private async void EngineAction_Click(object sender, RoutedEventArgs e)
    {
        var selectedKind = EngineCombo.SelectedItem is EngineChoice { Kind: { } kind }
            ? kind
            : _settingsService.Settings.EngineKindValue;
        var engine = ToInstallableEngine(selectedKind);

        if (_engineOperationInProgress)
        {
            // Clicking Stop on the busy install button cancels the download/install.
            if (_busyEngine == engine && !_busyEngineUninstalling && !_engineInstallStopping)
            {
                _engineInstallStopping = true;
                _engineInstallCts?.Cancel();
                EngineInstallStatusText.Text =
                    "Stopping " + EngineInstallCatalog.DisplayName(engine) + " installation...";
                RefreshEngineInstallUi();
            }
            return;
        }

        if (IsEngineInstalled(engine, _settingsService.Settings))
        {
            await UninstallEngineAsync(engine);
        }
        else
        {
            await InstallEngineAsync(engine);
        }
    }

    private async Task InstallEngineAsync(InstallableEngine engine)
    {
        var settings = _settingsService.Settings;
        var root = settings.EnginesFolder;
        var name = EngineInstallCatalog.DisplayName(engine);
        var target = Path.Combine(root, EngineInstallCatalog.TargetFolderName(engine));

        if (engine == InstallableEngine.Basalt)
        {
            var issue = EngineInstallService.CheckBasaltCompatibility(PcHardware.Detect());
            if (issue is not null)
            {
                EngineInstallStatusText.Visibility = Visibility.Visible;
                EngineInstallStatusText.Text = issue;
                AppendLog("[install] " + issue);
                MessageBox.Show(this, issue, "Basalt not supported on this PC",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        var answer = ConfirmDialog.Ask(
            this,
            "Install " + name + "?",
            "Install " + name + " in:\n\n" + target +
            "\n\nThe app will download the official release and install it there. " +
            "Any old incomplete files in the target folder are removed first. " +
            "You can change the Engines folder in Settings -> General.",
            approveText: "Install",
            denyText: "Cancel");

        if (answer != ConfirmResult.Approve) return;

        using var cts = new CancellationTokenSource();
        _engineInstallCts = cts;
        _engineInstallStopping = false;
        BeginEngineOperation(engine, uninstalling: false, "Preparing " + name + "...");
        AppendLog("[install] Installing " + name + " in \"" + target + "\".");

        var progress = new Progress<string>(message =>
        {
            if (_engineInstallStopping) return;
            EngineInstallStatusText.Text = message;
            AppendLog("[install] " + message);
        });

        try
        {
            var installedPath = await _engineInstaller.InstallAsync(engine, root, progress, cts.Token);
            var detected = EngineCatalog.Detect(settings);
            if (engine == InstallableEngine.Strata)
            {
                settings.StrataExePath = StrataLocator.FindStrata(root, null) ?? "";
            }

            // The engine picked in the AI engine dropdown is the one that was just
            // installed, so make it the active local engine.
            var installedKind = ToEngineKind(engine);
            settings.EngineKind = installedKind.ToString();
            settings.Port = EngineCatalog.Get(installedKind).DefaultPort;

            _settingsService.Save();
            UpdateEngineAvailabilityUi(detected);
            _ = RefreshModelsAsync();
            LoadSettingsIntoPanel();
            UpdateServerUi();

            EngineInstallStatusText.Text = name + " installed in " + installedPath + ".";
            AppendLog("[install] " + name + " installed in \"" + installedPath + "\".");
        }
        catch (OperationCanceledException)
        {
            EngineInstallStatusText.Text = name + " installation stopped. Unfinished files were removed.";
            AppendLog("[install] " + name + " installation stopped; unfinished files removed.");
            UpdateEngineAvailabilityUi();
            RefreshEngineInstallUi();
        }
        catch (Exception ex)
        {
            EngineInstallStatusText.Text = "Could not install " + name + ": " + ex.Message;
            AppendLog("[install] " + name + " install failed: " + ex.Message);
            MessageBox.Show(
                this,
                "Could not install " + name + ".\n\n" + ex.Message,
                "Install " + name,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            EndEngineOperation();
        }
    }

    private async Task UninstallEngineAsync(InstallableEngine engine)
    {
        var settings = _settingsService.Settings;
        var root = settings.EnginesFolder;
        var name = EngineInstallCatalog.DisplayName(engine);
        var installedPath = engine switch
        {
            InstallableEngine.Basalt => FindEngineExecutable(EngineKind.Basalt, settings),
            InstallableEngine.LlamaCpp => FindEngineExecutable(EngineKind.LlamaCpp, settings),
            InstallableEngine.Strata => StrataLocator.FindStrata(settings.EnginesFolder, settings.StrataExePath),
            _ => null
        };

        string target;
        try
        {
            target = _engineInstaller.ResolveEngineFolder(engine, root, installedPath);
        }
        catch (Exception ex)
        {
            EngineInstallStatusText.Visibility = Visibility.Visible;
            EngineInstallStatusText.Text = "Could not uninstall " + name + ": " + ex.Message;
            AppendLog("[install] " + name + " uninstall failed: " + ex.Message);
            MessageBox.Show(
                this,
                "Could not uninstall " + name + ".\n\n" + ex.Message,
                "Uninstall " + name,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        var answer = ConfirmDialog.Ask(
            this,
            "Uninstall " + name + "?",
            "Uninstall " + name + " from:\n\n" + target +
            "\n\nThis removes the engine's folder. Models, other engines and files outside it are not touched.",
            approveText: "Uninstall",
            denyText: "Cancel");

        if (answer != ConfirmResult.Approve) return;

        BeginEngineOperation(engine, uninstalling: true, "Uninstalling " + name + "...");
        AppendLog("[install] Uninstalling " + name + " from \"" + target + "\".");

        try
        {
            var removedPath = await Task.Run(() => _engineInstaller.Uninstall(engine, root, installedPath));
            switch (engine)
            {
                case InstallableEngine.Basalt:
                    settings.BasaltExePath = "";
                    break;
                case InstallableEngine.LlamaCpp:
                    settings.LlamaExePath = "";
                    break;
                case InstallableEngine.Strata:
                    settings.StrataExePath = "";
                    break;
            }

            var detected = EngineCatalog.Detect(settings);
            if (engine == InstallableEngine.Strata)
            {
                settings.StrataExePath = StrataLocator.FindStrata(root, null) ?? "";
            }

            AlignEngineKindWithDetected(detected);

            _settingsService.Save();
            UpdateEngineAvailabilityUi(detected);
            _ = RefreshModelsAsync();
            LoadSettingsIntoPanel();
            UpdateServerUi();

            EngineInstallStatusText.Text = name + " uninstalled from " + removedPath + ".";
            AppendLog("[install] " + name + " uninstalled from \"" + removedPath + "\".");
        }
        catch (Exception ex)
        {
            EngineInstallStatusText.Text = "Could not uninstall " + name + ": " + ex.Message;
            AppendLog("[install] " + name + " uninstall failed: " + ex.Message);
            MessageBox.Show(
                this,
                "Could not uninstall " + name + ".\n\n" + ex.Message,
                "Uninstall " + name,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            EndEngineOperation();
        }
    }

    private void BeginEngineOperation(InstallableEngine engine, bool uninstalling, string status)
    {
        _engineOperationInProgress = true;
        _busyEngine = engine;
        _busyEngineUninstalling = uninstalling;
        RefreshEngineInstallUi();
        EnginesFolderBox.IsEnabled = false;
        EnginesBrowseBtn.IsEnabled = false;
        EngineInstallStatusText.Visibility = Visibility.Visible;
        EngineInstallStatusText.Text = status;
        UpdateEngineSettingsLock();
    }

    private void EndEngineOperation()
    {
        _engineOperationInProgress = false;
        _busyEngine = null;
        _busyEngineUninstalling = false;
        _engineInstallStopping = false;
        _engineInstallCts = null;
        RefreshEngineInstallUi();
        UpdateEngineSettingsLock();
        EnginesFolderBox.IsEnabled = true;
        EnginesBrowseBtn.IsEnabled = true;
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync(autoUpdate: false);
    }

    /// <summary>
    /// Checks every installed local engine against its latest GitHub release and runs the
    /// download-link health check (automatically repairing or removing broken links).
    /// On demand an available update is prompted for; with <paramref name="autoUpdate"/>
    /// (startup) updates are installed to the latest version without asking.
    /// </summary>
    private async Task CheckForUpdatesAsync(bool autoUpdate)
    {
        if (_engineUpdateInProgress) return;
        _engineUpdateInProgress = true;
        CheckUpdatesButton.IsEnabled = false;
        var originalContent = CheckUpdatesButton.Content;
        CheckUpdatesButton.Content = "Checking…";
        AppendLog("[updates] Checking installed engines and download links…");

        try
        {
            var settings = _settingsService.Settings;
            var updateProgress = new Progress<string>(message => AppendLog("[updates] " + message));
            var healthProgress = new Progress<string>(message => AppendLog("[health] " + message));

            // Engine updates and download-link health are independent; run them together.
            var updateTask = _engineUpdateService.CheckInstalledAsync(settings, updateProgress);
            var healthTask = _healthService.CheckAndRepairAsync(healthProgress);
            await Task.WhenAll(updateTask, healthTask);

            var report = await updateTask;
            var health = await healthTask;

            AppendLog("[updates] " + report.Summary);
            AppendLog("[health] " + health.Summary);
            foreach (var status in report.Engines)
            {
                if (status.Error is not null)
                {
                    AppendLog($"[updates] {status.DisplayName}: check failed — {status.Error}");
                }
                else if (status.UpdateAvailable)
                {
                    AppendLog($"[updates] {status.DisplayName}: {status.InstalledVersion} -> {status.LatestVersion} available.");
                }
            }
            foreach (var repair in health.Repairs)
            {
                if (repair.Removed)
                {
                    AppendLog($"[health] Removed broken download entry: {repair.Link.Name} ({repair.Link.Url})");
                }
                else
                {
                    AppendLog($"[health] Updated download link for {repair.Link.Name}: {repair.ReplacementUrl}");
                }
            }

            var updates = report.Engines
                .Where(status => status.UpdateAvailable && status.Error is null)
                .ToList();
            if (updates.Count == 0)
            {
                AppendLog("[updates] All installed engines are up to date.");
                return;
            }

            if (!autoUpdate)
            {
                var detail = new StringBuilder();
                detail.AppendLine("New engine updates are available:");
                detail.AppendLine();
                foreach (var status in updates)
                {
                    detail.AppendLine($"  • {status.DisplayName}: {status.InstalledVersion} -> {status.LatestVersion}");
                }
                detail.AppendLine();
                detail.AppendLine("Download and install these updates automatically? " +
                                  "The AI server is stopped first if it is running.");

                var answer = ConfirmDialog.Ask(
                    this,
                    "Update available",
                    detail.ToString().TrimEnd(),
                    approveText: "Update automatically",
                    denyText: "Later");
                if (answer != ConfirmResult.Approve)
                {
                    AppendLog("[updates] Update postponed by user.");
                    return;
                }
            }

            await ApplyEngineUpdatesAsync(updates);
        }
        catch (Exception ex)
        {
            AppendLog("[updates] Update check failed: " + ex.Message);
        }
        finally
        {
            _engineUpdateInProgress = false;
            CheckUpdatesButton.Content = originalContent;
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Downloads and installs the new release for each engine that has an update
    /// available. The running server is stopped first (and restarted afterwards when it
    /// was running) so the engine files can be swapped safely.
    /// </summary>
    private async Task ApplyEngineUpdatesAsync(IReadOnlyList<EngineUpdateStatus> updates)
    {
        if (_engineOperationInProgress)
        {
            AppendLog("[updates] An engine install/uninstall is in progress; try the update again when it finishes.");
            return;
        }

        var settings = _settingsService.Settings;
        var root = settings.EnginesFolder;
        var wasRunning = _server.State is ServerState.Running or ServerState.Starting;
        if (wasRunning)
        {
            AppendLog("[updates] Stopping the AI server before updating engines…");
            await StopServerAsync();
        }

        var updatedAny = false;
        foreach (var status in updates)
        {
            var engine = status.Engine switch
            {
                EngineKind.Basalt => InstallableEngine.Basalt,
                EngineKind.LlamaCpp => InstallableEngine.LlamaCpp,
                EngineKind.Strata => InstallableEngine.Strata,
                _ => (InstallableEngine?)null
            };
            if (engine is null) continue;

            var installable = engine.Value;
            var name = EngineInstallCatalog.DisplayName(installable);
            var existingExe = FindEngineExecutable(status.Engine, settings);

            using var cts = new CancellationTokenSource();
            _engineInstallCts = cts;
            _engineInstallStopping = false;
            BeginEngineOperation(installable, uninstalling: false, $"Updating {name}…");
            CheckUpdatesButton.Content = "Updating " + name + "…";
            AppendLog($"[updates] Updating {name}: {status.InstalledVersion} -> {status.LatestVersion}.");

            var progress = new Progress<string>(message =>
            {
                if (_engineInstallStopping) return;
                EngineInstallStatusText.Text = message;
                AppendLog("[updates] " + message);
            });

            try
            {
                var installedPath = await _engineInstaller.UpdateAsync(
                    installable, root, existingExe, progress, cts.Token);

                var newExe = FindInstalledExecutable(status.Engine, installedPath);
                if (!string.IsNullOrWhiteSpace(newExe))
                {
                    switch (status.Engine)
                    {
                        case EngineKind.Basalt:
                            settings.BasaltExePath = newExe;
                            break;
                        case EngineKind.LlamaCpp:
                            settings.LlamaExePath = newExe;
                            break;
                        case EngineKind.Strata:
                            settings.StrataExePath = newExe;
                            break;
                    }
                }

                updatedAny = true;
                AppendLog($"[updates] {name} updated in \"{installedPath}\".");
            }
            catch (OperationCanceledException)
            {
                AppendLog($"[updates] {name} update stopped; the previous install was left in place.");
            }
            catch (Exception ex)
            {
                AppendLog($"[updates] Could not update {name}: {ex.Message}");
            }
            finally
            {
                EndEngineOperation();
            }
        }

        if (updatedAny)
        {
            var detected = EngineCatalog.Detect(settings);
            if (updates.Any(update => update.Engine == EngineKind.Strata))
            {
                settings.StrataExePath = StrataLocator.FindStrata(root, settings.StrataExePath) ?? settings.StrataExePath;
            }

            AlignEngineKindWithDetected(detected);
            _settingsService.Save();
            UpdateEngineAvailabilityUi(detected);
            await RefreshModelsAsync();
            LoadSettingsIntoPanel();
            UpdateServerUi();
            RefreshEngineInstallUi();
        }

        if (wasRunning)
        {
            AppendLog("[updates] Restarting the AI server with the updated engine…");
            await StartServerAsync(silent: true);
        }
    }

    private static string? FindInstalledExecutable(EngineKind kind, string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            var names = kind switch
            {
                EngineKind.Basalt => new[] { "basalt.exe" },
                EngineKind.LlamaCpp => new[] { "llama-server.exe" },
                EngineKind.Strata => new[] { "strata.exe", "strata.cmd" },
                _ => []
            };
            foreach (var name in names)
            {
                var found = Directory.EnumerateFiles(folder, name, SearchOption.AllDirectories)
                    .FirstOrDefault(EngineCatalog.IsUsableExecutableFile);
                if (found is not null) return found;
            }
        }
        catch
        {
            // Detection below still has the previous path/folder scan as fallback.
        }

        return null;
    }

    /// <summary>
    /// Re-runs engine detection (after the user installs an engine while the app is open),
    /// persists any newly found paths, switches to an installed engine when the selected
    /// one is missing, then refreshes the model list and the enabled/disabled state.
    /// </summary>
    private void RecheckEngines_Click(object sender, RoutedEventArgs e)
    {
        var settings = _settingsService.Settings;
        var detected = EngineCatalog.Detect(settings);

        AlignEngineKindWithDetected(detected);

        _settingsService.Save();

        UpdateEngineAvailabilityUi(detected);
        _ = RefreshModelsAsync();
        LoadSettingsIntoPanel();
        UpdateServerUi();
        RefreshEngineInstallUi();

        AppendLog(HasEngineInstalled
            ? "[app] Local AI engine found: " + string.Join(", ", detected.Select(k => EngineCatalog.Get(k).DisplayName)) + ". Server controls are now enabled."
            : "[app] Still no local AI engine found. Install one from the AI panel, then press Re-check again.");
    }

    /// <summary>
    /// Detects installed engines and reflects the result in the UI: with no engine
    /// found, the warning banner shows and every server/chat control is disabled.
    /// The ☰ menu, the About/Settings panels and the banner's buttons stay enabled
    /// so the user can install an engine and recover without restarting.
    /// </summary>
    private void UpdateEngineAvailabilityUi(List<EngineKind>? detected = null)
    {
        var settings = _settingsService.Settings;
        detected ??= EngineCatalog.Detect(settings);
        HasEngineInstalled = detected.Count > 0;
        // Remote mode chats without any local engine, so the no-engine guard stands down.
        var missing = !HasEngineInstalled && !settings.IsRemoteMode;

        NoEngineBanner.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        UpdateNoModelBanner();

        ToggleBtn.IsEnabled = !missing && CanStartLocalServer();
        ModelCombo.IsEnabled = !missing;
        // Managing the model folder and reading/exporting the log works without an engine
        // (and is exactly what you need while installing one), so these stay available.
        OpenModelsFolderBtn.IsEnabled = true;

        MainChatView.NoEngineInstalled = missing;
        _quickChat.NoEngineInstalled = missing;

        var tray = (System.Windows.Application.Current as App)?.Tray;
        tray?.SetEngineAvailable(!missing);
        tray?.SetRemoteMode(settings.IsRemoteMode);
    }

    /// <summary>
    /// Shows the no-model warning banner when the local AI source has an engine
    /// installed but no model is available/selected. Hidden in remote mode, while no
    /// engine is installed (the no-engine banner covers that), and as soon as a model
    /// exists and is selected (e.g. after changing the Models folder).
    /// </summary>
    private void UpdateNoModelBanner()
    {
        if (NoModelBanner is null) return;

        var settings = _settingsService.Settings;
        var localMode = !settings.IsRemoteMode;
        var noModel = localMode && HasEngineInstalled && ModelCombo.SelectedItem is not ModelItem;
        NoModelBanner.Visibility = noModel ? Visibility.Visible : Visibility.Collapsed;
        if (!noModel) return;

        var hasAnyModels = (ModelCombo.ItemsSource as IEnumerable<ModelItem>)?.Any() == true ||
                           ModelCombo.Items.Count > 0;
        var engineName = EngineCatalog.Get(settings.EngineKindValue).DisplayName;
        if (hasAnyModels)
        {
            NoModelBannerTitle.Text = "⚠  No model selected";
            NoModelBannerText.Text =
                $"Pick a model for {engineName} in the AI panel (☰ menu), or press Download model.";
        }
        else
        {
            NoModelBannerTitle.Text = "⚠  No local AI model found";
            NoModelBannerText.Text =
                $"No models were found in \"{settings.ModelsFolder}\". Download one, put a model file there, " +
                "or change the Models folder in Settings → General.";
        }
    }

    private void DownloadModelFromBanner_Click(object sender, RoutedEventArgs e)
    {
        ShowAiPanel();
        DownloadModels_Click(sender, e);
    }

    /// <summary>
    /// Keeps the selected engine in step with what is installed: if the stored engine
    /// is missing while another was detected, switches to the first detected engine
    /// (and its port). Returns true when it changed the settings.
    /// </summary>
    private bool AlignEngineKindWithDetected(IReadOnlyList<EngineKind> detected)
    {
        var settings = _settingsService.Settings;
        var choices = EngineCatalog.SelectableEngines(detected);
        var resolved = EngineCatalog.ResolveSelection(settings.EngineKindValue, choices);
        if (resolved is null) return false;

        // Keep an explicit choice the user already made when it is installed;
        // otherwise auto-select what suits this PC (Basalt on strong NVIDIA PCs,
        // llama.cpp on weaker/any-GPU machines).
        var hasExplicitInstalledChoice = !string.IsNullOrWhiteSpace(settings.EngineKind) &&
                                         choices.Contains(settings.EngineKindValue);
        var selected = hasExplicitInstalledChoice
            ? resolved.Value
            : EngineCatalog.RecommendEngine(choices, PcHardware.Detect()) ?? resolved.Value;

        if (string.Equals(settings.EngineKind, selected.ToString(), StringComparison.OrdinalIgnoreCase))
            return false;

        settings.EngineKind = selected.ToString();
        settings.Port = EngineCatalog.Get(selected).DefaultPort;
        return true;
    }

    /// <summary>
    /// Re-detects installed engines and refreshes the AI engine picker: when the stored
    /// engine is not installed, the first detected engine is selected automatically (and
    /// its settings saved). Called when the Local engine AI source is selected so the
    /// engine picker always reflects an engine installed on this PC.
    /// </summary>
    private void SyncDetectedEngineSelection()
    {
        var settings = _settingsService.Settings;
        var detected = EngineCatalog.Detect(settings);
        if (AlignEngineKindWithDetected(detected)) _settingsService.Save();
        var choices = EngineCatalog.SelectableEngines(detected);

        // The AI engine dropdown always lists every engine so an uninstalled one can be
        // picked for installation. Rebuild it when it is missing entries.
        var listed = EngineCombo.Items.OfType<EngineChoice>().Select(c => c.Kind).ToList();
        var allKinds = Enum.GetValues<EngineKind>();
        var inSync = listed.Count == allKinds.Length &&
                     listed.SequenceEqual(allKinds.Select(k => (EngineKind?)k));
        if (!inSync)
        {
            var wasLoading = _loadingSettings;
            _loadingSettings = true;
            try
            {
                EngineCombo.Items.Clear();
                foreach (var kind in allKinds)
                {
                    EngineCombo.Items.Add(new EngineChoice
                    {
                        Kind = kind,
                        Label = EngineCatalog.Get(kind).DisplayName
                    });
                }
            }
            finally
            {
                _loadingSettings = wasLoading;
            }
        }

        var selectedKind = EngineCatalog.ResolveSelection(settings.EngineKindValue, choices)
                           ?? settings.EngineKindValue;
        var selectedItem = EngineCombo.Items
            .OfType<EngineChoice>()
            .FirstOrDefault(c => c.Kind == selectedKind)
            ?? EngineCombo.Items[0];
        if (!ReferenceEquals(EngineCombo.SelectedItem, selectedItem))
        {
            var wasLoading = _loadingSettings;
            _loadingSettings = true;
            try
            {
                EngineCombo.SelectedItem = selectedItem;
            }
            finally
            {
                _loadingSettings = wasLoading;
            }
        }

        UpdateEngineAvailabilityUi(detected);
        RefreshEngineInstallUi();
    }

    private void LoadSettingsIntoPanel()
    {
        // Filling the controls fires change events; the auto-save handlers must ignore them.
        _loadingSettings = true;

        var settings = _settingsService.Settings;

        var detected = EngineCatalog.Detect(settings);
        if (AlignEngineKindWithDetected(detected)) _settingsService.Save();

        // The AI engine dropdown lists every installable engine so an uninstalled one can
        // be selected and installed with the button next to it.
        EngineCombo.Items.Clear();
        foreach (var kind in Enum.GetValues<EngineKind>())
        {
            EngineCombo.Items.Add(new EngineChoice
            {
                Kind = kind,
                Label = EngineCatalog.Get(kind).DisplayName
            });
        }
        EngineCombo.SelectedItem = EngineCombo.Items
            .OfType<EngineChoice>()
            .FirstOrDefault(c => c.Kind == settings.EngineKindValue)
            ?? EngineCombo.Items[0];

        ModelsFolderBox.Text = SettingsService.DisplayPath(settings.ModelsFolder);
        EnginesFolderBox.Text = SettingsService.DisplayPath(settings.EnginesFolder);
        ResourcesFolderBox.Text = SettingsService.DisplayPath(settings.ResourcesFolder);
        TrainingFolderBox.Text = SettingsService.DisplayPath(settings.TrainingFolder);
        LogFolderBox.Text = SettingsService.DisplayPath(settings.LogFolder);
        UpdateTrainingStatus(settings.TrainingFolder);
        PortBox.Text = EffectivePort(settings).ToString(CultureInfo.InvariantCulture);

        TempBox.Text = settings.Temperature.ToString(CultureInfo.CurrentCulture);
        AgentTimeLimitBox.Text = settings.AgentTaskTimeLimitSeconds.ToString(CultureInfo.InvariantCulture);
        SystemPromptBox.Text = settings.SystemPrompt;

        RunAtStartupCheck.IsChecked = settings.RunAtStartup;
        MinimizeToTrayCheck.IsChecked = settings.MinimizeToTrayOnMinimize;
        MinimizeOnCloseCheck.IsChecked = settings.MinimizeToTrayOnClose;
        AlwaysOnTopCheck.IsChecked = settings.AlwaysOnTop;
        BypassConfirmationsCheck.IsChecked = settings.BypassToolConfirmations;
        AutoCheckUpdatesCheck.IsChecked = settings.AutoCheckUpdatesOnStartup;
        WebChatEnabledCheck.IsChecked = settings.WebChatEnabled;
        WebChatPortBox.Text = settings.WebChatPort.ToString(CultureInfo.InvariantCulture);
        ExternalApiEnabledCheck.IsChecked = settings.ExternalApiEnabled;
        LocalApiTokenBox.Text = settings.LocalApiToken ?? "";

        _capturingHotkey = false;
        _currentHotkey = settings.QuickChatHotkey ?? "";
        UpdateHotkeyButtonText();

        if (ThemeCombo.Items.Count == 0)
        {
            foreach (var themeName in ThemeCatalog.ThemeNames) ThemeCombo.Items.Add(themeName);
        }
        var themeIndex = ThemeCatalog.ThemeNames
            .ToList()
            .FindIndex(name => string.Equals(name, ThemeCatalog.Normalize(settings.Theme), StringComparison.OrdinalIgnoreCase));
        ThemeCombo.SelectedIndex = themeIndex >= 0 ? themeIndex : 0;

        // --- AI source / remote profile ---
        if (AiSourceCombo.Items.Count == 0)
        {
            AiSourceCombo.Items.Add("Local engine");
            AiSourceCombo.Items.Add("Remote API");
        }
        AiSourceCombo.SelectedIndex = settings.IsRemoteMode ? 1 : 0;

        if (RemoteProviderCombo.Items.Count == 0)
        {
            foreach (var preset in RemoteProviderCatalog.Presets) RemoteProviderCombo.Items.Add(preset.Name);
        }
        var providerName = RemoteProviderCatalog.Find(settings.RemoteProvider)?.Name ?? settings.RemoteProvider;
        var providerIndex = RemoteProviderCatalog.Presets
            .ToList()
            .FindIndex(p => string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));
        RemoteProviderCombo.SelectedIndex = providerIndex >= 0 ? providerIndex : 0;

        RemoteBaseUrlBox.Text = settings.RemoteBaseUrl ?? "";
        var plainKey = RemoteApiKeyProtector.Unprotect(settings.RemoteApiKeyProtected);
        RemoteApiKeyBox.Password = plainKey;
        RemoteApiKeyTextBox.Text = plainKey;
        RemoteShowKeyCheck.IsChecked = false;
        RemoteApiKeyTextBox.Visibility = Visibility.Collapsed;
        RemoteApiKeyBox.Visibility = Visibility.Visible;

        PopulateRemoteModelCombo(settings.RemoteModelCache, settings.RemoteModel);
        RemoteStatusText.Text = settings.IsRemoteMode
            ? "Remote mode is on."
            : "Press Refresh for models, or type one.";

        // --- Image generation ---
        if (ImageGenProviderCombo.Items.Count == 0)
        {
            ImageGenProviderCombo.Items.Add("Off");
            ImageGenProviderCombo.Items.Add("ComfyUI");
            ImageGenProviderCombo.Items.Add("OpenAI-compatible API");
        }
        ImageGenProviderCombo.SelectedIndex = ImageGenProviderIndex(settings.ImageGenProvider);
        ImageGenBaseUrlBox.Text = settings.ImageGenBaseUrl ?? "";
        PopulateImageGenModelCombo(settings.ImageGenModelCache, settings.ImageGenModel);
        ImageGenStatusText.Text = "Press Refresh for models, or type one.";
        var imagePlainKey = RemoteApiKeyProtector.Unprotect(settings.ImageGenApiKeyProtected);
        ImageGenApiKeyBox.Password = imagePlainKey;
        ImageGenApiKeyTextBox.Text = imagePlainKey;
        ImageGenShowKeyCheck.IsChecked = false;
        ImageGenApiKeyTextBox.Visibility = Visibility.Collapsed;
        ImageGenApiKeyBox.Visibility = Visibility.Visible;
        ComfyUiBaseUrlBox.Text = settings.ComfyUiBaseUrl ?? "";
        ComfyUiWorkflowPathBox.Text = string.IsNullOrWhiteSpace(settings.ComfyUiWorkflowJsonPath)
            ? ""
            : SettingsService.DisplayPath(settings.ComfyUiWorkflowJsonPath);
        UpdateImageGenUi();

        _loadingSettings = false;
        ThemeManager.Apply(settings.Theme);
        UpdateAiSourceUi();
        UpdateTaskTopmost();
    }

    /// <summary>
    /// Applies the active AI source (Local engine or Remote API) to the shared header and
    /// AI panel. Both the Local Engine and Remote API cards always stay visible so either
    /// profile can be viewed and edited regardless of the active source.
    /// </summary>
    private void UpdateAiSourceUi()
    {
        var remote = _settingsService.Settings.IsRemoteMode;

        // Both profile cards always show, independent of the AI source picked in Settings.
        LocalEngineCard.Visibility = Visibility.Visible;
        RemoteApiCard.Visibility = Visibility.Visible;
        RemoteModelsPanel.Visibility = Visibility.Visible;
        ModelSectionPanel.Visibility = Visibility.Visible;
        LocalConnectionRow.Visibility = Visibility.Visible;
        DownloadModelsBtn.Visibility = Visibility.Visible;
        ToggleBtn.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
        ModelDownloadStatusText.Visibility = string.IsNullOrWhiteSpace(ModelDownloadStatusText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        // The Engines, Models and Resources folders are app-wide settings independent
        // of the running engine / AI source, so they stay editable like Resources.
        ModelsFolderBox.IsEnabled = true;
        ModelsBrowseBtn.IsEnabled = true;
        EnginesFolderBox.IsEnabled = !_engineOperationInProgress;
        EnginesBrowseBtn.IsEnabled = !_engineOperationInProgress;
        ResourcesFolderBox.IsEnabled = true;
        ResourcesBrowseBtn.IsEnabled = true;
        TrainingFolderBox.IsEnabled = true;
        TrainingBrowseBtn.IsEnabled = true;
        TrainingOpenBtn.IsEnabled = true;
        TrainingClearBtn.IsEnabled = true;
        LogFolderBox.IsEnabled = true;
        LogBrowseBtn.IsEnabled = true;
        PortBox.IsEnabled = true;
        UpdateEngineSettingsLock();
        _chatController.RefreshAvailability();
        (System.Windows.Application.Current as App)?.Tray?.SetRemoteMode(remote);
    }

    /// <summary>
    /// While the local server is running (or starting), AI-engine-related settings are
    /// locked: engine and AI source (switching would stop the server). They re-enable
    /// when the server stops. Per-request settings (temperature, agent limit, system
    /// prompt) and the folder settings stay editable.
    /// </summary>
    private void UpdateEngineSettingsLock()
    {
        var locked = _server.State is ServerState.Running or ServerState.Starting;

        EngineCombo.IsEnabled = !locked && !_engineOperationInProgress;
        AiSourceCombo.IsEnabled = !locked;

        EngineCombo.ToolTip = locked
            ? "Stop the server to change the AI engine."
            : "Pick a local AI engine. Installed engines can be used right away; install or uninstall the selected engine with the button next to it.";

        DownloadModelsBtn.IsEnabled = HasEngineInstalled;
        DownloadModelsBtn.ToolTip = !HasEngineInstalled
            ? "No local AI engine installed. Install one with the AI engine button first."
            : "Open the model download page and refresh model detection for the selected AI engine.";
    }

    private void PopulateRemoteModelCombo(List<string>? models, string? selectedModel)
    {
        RemoteModelCombo.Items.Clear();
        if (models is not null)
        {
            foreach (var model in models)
            {
                if (!string.IsNullOrWhiteSpace(model)) RemoteModelCombo.Items.Add(model);
            }
        }
        // Editable combo: Text shows the current value even when it is not in the fetched list.
        RemoteModelCombo.Text = selectedModel ?? "";
    }

    private void UpdateHotkeyButtonText()
    {
        if (_capturingHotkey)
        {
            QuickChatHotkeyBtn.Content = new TextBlock
            {
                Text = "Press a key combination… (Esc cancels)",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            return;
        }

        QuickChatHotkeyBtn.Content = BuildHotkeyKeycaps(HotkeyGesture.DisplayFor(_currentHotkey));
    }

    /// <summary>Renders a gesture like Ctrl+Shift+OemTilde (displayed backtick) as separate key caps.</summary>
    private UIElement BuildHotkeyKeycaps(string gesture)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };

        if (string.IsNullOrWhiteSpace(gesture))
        {
            var notSet = new TextBlock
            {
                Text = "Not set",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            notSet.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            panel.Children.Add(notSet);
            return panel;
        }

        foreach (var raw in gesture.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = raw.Trim();
            if (text.Length == 0) continue;

            var keycap = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 5, 0),
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            keycap.SetResourceReference(Border.BackgroundProperty, "ComboHoverBrush");
            keycap.SetResourceReference(Border.BorderBrushProperty, "InputBorderBrush");
            ((TextBlock)keycap.Child).SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            panel.Children.Add(keycap);
        }

        return panel;
    }

    private void QuickChatHotkeyBtn_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = true;
        // Suspend the registered hotkey so the pressed combination reaches
        // this button instead of toggling the popup globally.
        _hotkey?.Suspend();
        UpdateHotkeyButtonText();
        QuickChatHotkeyBtn.Focus();
    }

    private void ClearQuickChatHotkey_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = false;
        ApplyQuickChatHotkey("");
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        if (ThemeCombo.SelectedItem is not string selected) return;

        var themeName = ThemeCatalog.Normalize(selected);
        var settings = _settingsService.Settings;
        if (string.Equals(settings.Theme, themeName, StringComparison.OrdinalIgnoreCase)) return;

        settings.Theme = themeName;
        _settingsService.Save();
        ThemeManager.Apply(themeName);
        AppendLog($"[app] Theme: {themeName}");
    }

    /// <summary>
    /// Applies a hotkey change immediately (settings auto-save). If the new
    /// combination cannot be registered, the old one is restored by the
    /// service, the button reverts to it, and false is returned.
    /// </summary>
    private bool ApplyQuickChatHotkey(string gesture)
    {
        var settings = _settingsService.Settings;
        var previous = settings.QuickChatHotkey ?? "";

        if (!string.Equals(gesture, previous, StringComparison.OrdinalIgnoreCase))
        {
            if (_hotkey is not null && !_hotkey.TryApply(gesture, out var error))
            {
                ShowSettingsError(error);
                _currentHotkey = previous;
                UpdateHotkeyButtonText();
                return false;
            }

            settings.QuickChatHotkey = gesture;
            _settingsService.Save();
        }

        _currentHotkey = gesture;
        UpdateHotkeyButtonText();
        AppendLog($"[app] Quick chat hotkey: {HotkeyGesture.DisplayFor(gesture)}");
        return true;
    }

    private void QuickChatHotkeyBtn_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturingHotkey) return;
        e.Handled = true;

        if (e.Key == Key.Escape)
        {
            _capturingHotkey = false;
            _hotkey?.Resume();
            _currentHotkey = _settingsService.Settings.QuickChatHotkey ?? "";
            UpdateHotkeyButtonText();
            return;
        }

        // Ignore modifier-only presses; wait for the actual key.
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System)
        {
            return;
        }

        var modifiers = Keyboard.Modifiers;
        if (!HotkeyGesture.HasRequiredModifier(modifiers))
        {
            QuickChatHotkeyBtn.Content = "Needs Ctrl, Alt or Win + a key, try again…";
            return;
        }

        _capturingHotkey = false;
        // Applies immediately; the service replaces the suspended registration.
        ApplyQuickChatHotkey(HotkeyGesture.Format(modifiers, e.Key));
    }

    private void BrowseModelsFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the models folder"
        };

        var modelsInitial = SettingsService.ResolveRuntimePath(ModelsFolderBox.Text);
        if (Directory.Exists(modelsInitial)) dialog.InitialDirectory = modelsInitial;
        if (dialog.ShowDialog(this) != true) return;

        ModelsFolderBox.Text = SettingsService.DisplayPath(dialog.FolderName);
        ApplyModelsFolder(dialog.FolderName);
    }

    private void BrowseEnginesFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the Engines folder"
        };

        var enginesInitial = SettingsService.ResolveRuntimePath(EnginesFolderBox.Text);
        if (Directory.Exists(enginesInitial)) dialog.InitialDirectory = enginesInitial;
        if (dialog.ShowDialog(this) != true) return;

        EnginesFolderBox.Text = SettingsService.DisplayPath(dialog.FolderName);
        ApplyEnginesFolder(dialog.FolderName);
    }

    private void BrowseResourcesFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the resources folder"
        };

        var resourcesInitial = SettingsService.ResolveRuntimePath(ResourcesFolderBox.Text);
        if (Directory.Exists(resourcesInitial)) dialog.InitialDirectory = resourcesInitial;
        if (dialog.ShowDialog(this) != true) return;

        ResourcesFolderBox.Text = SettingsService.DisplayPath(dialog.FolderName);
        ApplyResourcesFolder(dialog.FolderName);
    }

    private void BrowseTrainingFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the training folder"
        };

        var trainingInitial = SettingsService.ResolveRuntimePath(TrainingFolderBox.Text);
        if (Directory.Exists(trainingInitial)) dialog.InitialDirectory = trainingInitial;
        if (dialog.ShowDialog(this) != true) return;

        TrainingFolderBox.Text = SettingsService.DisplayPath(dialog.FolderName);
        ApplyTrainingFolder(dialog.FolderName);
    }

    private void BrowseLogFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the log folder"
        };

        var logInitial = SettingsService.ResolveRuntimePath(LogFolderBox.Text);
        if (Directory.Exists(logInitial)) dialog.InitialDirectory = logInitial;
        if (dialog.ShowDialog(this) != true) return;

        LogFolderBox.Text = SettingsService.DisplayPath(dialog.FolderName);
        ApplyLogFolder(dialog.FolderName);
    }

    // ---------------------------------------------------------------------
    // Settings auto-save: every control applies its change immediately.
    // Numeric boxes apply as soon as the text parses; invalid text is left
    // alone while typing and reverted on LostFocus. Folder/system prompt
    // apply on LostFocus (Browse applies at once). No Save/Cancel needed.
    // ---------------------------------------------------------------------

    private void EngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        if (EngineCombo.SelectedItem is not EngineChoice { Kind: { } selectedKind }) return;

        // Highlight whether the newly picked engine is installed (Install / Uninstall).
        RefreshEngineInstallUi();

        var settings = _settingsService.Settings;
        // Uninstalled engines are listed so they can be installed; do not switch the
        // active local engine to one that is not on this PC yet.
        if (!IsEngineInstalled(ToInstallableEngine(selectedKind), settings)) return;

        var kind = selectedKind.ToString();
        if (string.Equals(kind, settings.EngineKind, StringComparison.OrdinalIgnoreCase)) return;

        settings.EngineKind = kind;
        settings.Port = EngineCatalog.Get(selectedKind).DefaultPort;
        _settingsService.Save();

        _ = RefreshModelsAsync();
        AppendLog("[app] Engine changed. Restart the server to apply.");
    }

    private sealed class EngineChoice
    {
        public EngineKind? Kind { get; init; }
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    // ---------------------------------------------------------------------
    // AI source / remote profile (auto-save like the rest of Settings)
    // ---------------------------------------------------------------------

    private void AiSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        if (AiSourceCombo.SelectedIndex < 0) return;

        var settings = _settingsService.Settings;
        var remote = AiSourceCombo.SelectedIndex == 1;
        if (remote == settings.IsRemoteMode) return;

        settings.AiSource = remote ? "Remote" : "Local";
        _settingsService.Save();

        // Switching to Remote hides Start/Stop, so stop a running local engine now.
        if (remote)
        {
            if (_server.State is ServerState.Running or ServerState.Starting)
            {
                AppendLog("[app] Remote mode selected: stopping the local engine (switch back to Local engine to use it again).");
                _ = StopServerFromTrayAsync();
            }
        }
        else
        {
            // Local engine source selected: detect installed engines and automatically
            // pick the first detected one when the stored choice is not installed (or
            // refresh the picker so the first installed engine is selected).
            SyncDetectedEngineSelection();
        }
        UpdateAiSourceUi();
        UpdateEngineAvailabilityUi();
        _ = RefreshModelsAsync();
        UpdateServerUi();
        UpdateWebChatServer();
        _chatController.RefreshAvailability();
        AppendLog(remote
            ? "[app] AI source switched to Remote API. Chat (desktop, quick chat and browser) now uses the remote profile in Settings → AI settings; no local server is needed."
            : "[app] AI source switched to the local engine. Press Start in the header to launch it.");
    }

    private void RemoteProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        if (RemoteProviderCombo.SelectedItem is not string name) return;

        var settings = _settingsService.Settings;
        settings.RemoteProvider = name;
        var preset = RemoteProviderCatalog.DefaultBaseUrl(name);
        if (preset.Length > 0)
        {
            settings.RemoteBaseUrl = preset;
            RemoteBaseUrlBox.Text = preset;
        }
        _settingsService.Save();
        RemoteStatusText.Text = string.Equals(name, "Custom", StringComparison.OrdinalIgnoreCase)
            ? "Enter a base URL."
            : $"{name} preset. Paste key, press Refresh.";
    }

    private void RemoteBaseUrl_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyRemoteBaseUrl(RemoteBaseUrlBox.Text);
    }

    private void ApplyRemoteBaseUrl(string? text)
    {
        var settings = _settingsService.Settings;
        var normalized = RemoteModelService.NormalizeBaseUrl(text);
        if (normalized.Length == 0)
        {
            RemoteBaseUrlBox.Text = settings.RemoteBaseUrl ?? "";
            return;
        }
        if (!string.Equals(normalized, settings.RemoteBaseUrl, StringComparison.Ordinal))
        {
            settings.RemoteBaseUrl = normalized;
            _settingsService.Save();
        }
        RemoteBaseUrlBox.Text = normalized;
    }

    private void ApplyRemoteApiKey(string? plainKey)
    {
        var settings = _settingsService.Settings;
        var trimmed = (plainKey ?? "").Trim();
        var current = RemoteApiKeyProtector.Unprotect(settings.RemoteApiKeyProtected);
        if (string.Equals(trimmed, current, StringComparison.Ordinal)) return;
        settings.RemoteApiKeyProtected = RemoteApiKeyProtector.Protect(trimmed);
        _settingsService.Save();
        AppendLog(trimmed.Length == 0
            ? "[app] Remote API key cleared."
            : "[app] Remote API key saved (encrypted with Windows DPAPI for this user).");
    }

    private string CurrentRemoteApiKeyText() =>
        RemoteApiKeyTextBox.Visibility == Visibility.Visible ? RemoteApiKeyTextBox.Text : RemoteApiKeyBox.Password;

    private void RemoteApiKeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyRemoteApiKey(RemoteApiKeyBox.Password);
        RemoteApiKeyTextBox.Text = RemoteApiKeyBox.Password;
    }

    private void RemoteApiKeyTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyRemoteApiKey(RemoteApiKeyTextBox.Text);
        RemoteApiKeyBox.Password = RemoteApiKeyTextBox.Text;
    }

    private void RemoteShowKeyCheck_Changed(object sender, RoutedEventArgs e)
    {
        var show = RemoteShowKeyCheck.IsChecked == true;
        if (show)
        {
            RemoteApiKeyTextBox.Text = RemoteApiKeyBox.Password;
            RemoteApiKeyTextBox.Visibility = Visibility.Visible;
            RemoteApiKeyBox.Visibility = Visibility.Collapsed;
            RemoteApiKeyTextBox.Focus();
            RemoteApiKeyTextBox.SelectAll();
        }
        else
        {
            RemoteApiKeyBox.Password = RemoteApiKeyTextBox.Text;
            RemoteApiKeyBox.Visibility = Visibility.Visible;
            RemoteApiKeyTextBox.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyRemoteModel(string? text)
    {
        var settings = _settingsService.Settings;
        var model = (text ?? "").Trim();
        settings.RemoteModelCache ??= new List<string>();
        if (model.Length > 0 && !settings.RemoteModelCache.Contains(model))
        {
            settings.RemoteModelCache.Add(model);
        }
        if (!string.Equals(model, settings.RemoteModel, StringComparison.Ordinal))
        {
            settings.RemoteModel = model;
            _settingsService.Save();
            UpdateServerUi();
            _chatController.RefreshAvailability();
            UpdateWebChatUi();
        }
    }

    private void RemoteModelCombo_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyRemoteModel(RemoteModelCombo.Text);
    }

    /// <summary>Saves whatever is currently typed in the remote controls (used before Refresh/Test).</summary>
    private void ApplyRemoteControlsToSettings()
    {
        ApplyRemoteBaseUrl(RemoteBaseUrlBox.Text);
        ApplyRemoteApiKey(CurrentRemoteApiKeyText());
        ApplyRemoteModel(RemoteModelCombo.Text);
    }

    private async void RemoteRefreshModels_Click(object sender, RoutedEventArgs e) =>
        await RefreshRemoteModelsAsync(testOnly: false);

    private async void RemoteTest_Click(object sender, RoutedEventArgs e) =>
        await RefreshRemoteModelsAsync(testOnly: true);

    private async Task RefreshRemoteModelsAsync(bool testOnly)
    {
        if (_loadingSettings) return;
        ApplyRemoteControlsToSettings();

        var settings = _settingsService.Settings;
        RemoteRefreshModelsBtn.IsEnabled = false;
        RemoteTestBtn.IsEnabled = false;
        RemoteStatusText.Text = $"Contacting {settings.RemoteProvider}…";
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var plainKey = RemoteApiKeyProtector.Unprotect(settings.RemoteApiKeyProtected);
            var models = await RemoteModelService.FetchModelsAsync(
                settings.RemoteBaseUrl, plainKey, settings.RemoteProvider);
            stopwatch.Stop();

            settings.RemoteModelCache = models;
            if (string.IsNullOrWhiteSpace(settings.RemoteModel) && models.Count > 0)
            {
                settings.RemoteModel =
                    models.FirstOrDefault(m => m.Contains("flash-lite", StringComparison.OrdinalIgnoreCase)) ??
                    models.FirstOrDefault(m => m.Contains("flash", StringComparison.OrdinalIgnoreCase)) ??
                    models[0];
            }
            _settingsService.Save();
            PopulateRemoteModelCombo(models, settings.RemoteModel);
            UpdateWebChatUi();
            RemoteStatusText.Text = testOnly
                ? $"OK: {models.Count} models in {stopwatch.ElapsedMilliseconds} ms."
                : $"Loaded {models.Count} models.";
            AppendLog($"[app] Remote {(testOnly ? "connection test" : "model refresh")} OK: {models.Count} model(s) from {settings.RemoteProvider} in {stopwatch.ElapsedMilliseconds} ms.");
            _ = RefreshModelsAsync();
            UpdateServerUi();
            _chatController.RefreshAvailability();
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            RemoteStatusText.Text = ex.Message;
            AppendLog($"[app] Remote {(testOnly ? "connection test" : "model refresh")} failed: {ex.Message}");
        }
        finally
        {
            RemoteRefreshModelsBtn.IsEnabled = true;
            RemoteTestBtn.IsEnabled = true;
        }
    }

    private void BehaviorCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        var settings = _settingsService.Settings;
        settings.RunAtStartup = RunAtStartupCheck.IsChecked == true;
        settings.MinimizeToTrayOnMinimize = MinimizeToTrayCheck.IsChecked == true;
        settings.MinimizeToTrayOnClose = MinimizeOnCloseCheck.IsChecked == true;
        settings.AlwaysOnTop = AlwaysOnTopCheck.IsChecked == true;
        settings.BypassToolConfirmations = BypassConfirmationsCheck.IsChecked == true;
        settings.AutoCheckUpdatesOnStartup = AutoCheckUpdatesCheck.IsChecked == true;
        settings.WebChatEnabled = WebChatEnabledCheck.IsChecked == true;
        settings.ExternalApiEnabled = ExternalApiEnabledCheck.IsChecked == true;

        _settingsService.Save();
        StartupManager.Apply(settings.RunAtStartup);
        UpdateWebChatServer();
        // Always on top applies immediately.
        UpdateTaskTopmost();
    }

    private void LocalApiTokenBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        var settings = _settingsService.Settings;
        var token = LocalApiTokenBox.Text.Trim();
        LocalApiTokenBox.Text = token;
        if (!string.Equals(settings.LocalApiToken, token, StringComparison.Ordinal))
        {
            settings.LocalApiToken = token;
            _settingsService.Save();
        }
        UpdateWebChatUi();
    }

    /// <summary>Applies the "Always on top" preference to every app window.</summary>
    private void UpdateTaskTopmost()
    {
        WindowSettings.ApplyAlwaysOnTopToAllWindows();
    }

    private void NumericSetting_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyNumericSetting(sender as TextBox, revertIfInvalid: false);
    }

    private void NumericSetting_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyNumericSetting(sender as TextBox, revertIfInvalid: true);
    }

    private bool ApplyNumericSetting(TextBox? box, bool revertIfInvalid)
    {
        if (box is null) return false;

        var settings = _settingsService.Settings;
        var text = box.Text.Trim();

        switch (box.Name)
        {
            case nameof(TempBox):
                if (TryParseSettingsDouble(box.Text, out var temperature) && temperature is >= 0 and <= 2)
                {
                    if (settings.Temperature != temperature)
                    {
                        settings.Temperature = temperature;
                        _settingsService.Save();
                    }

                    return true;
                }

                if (revertIfInvalid) box.Text = settings.Temperature.ToString(CultureInfo.CurrentCulture);
                return false;

            case nameof(AgentTimeLimitBox):
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var agentLimit))
                {
                    // 0 = no limit; when set, minimum is 5 seconds.
                    var normalizedLimit = agentLimit <= 0 ? 0 : Math.Max(5, agentLimit);
                    if (settings.AgentTaskTimeLimitSeconds != normalizedLimit)
                    {
                        settings.AgentTaskTimeLimitSeconds = normalizedLimit;
                        _settingsService.Save();
                    }

                    if (revertIfInvalid) box.Text = normalizedLimit.ToString(CultureInfo.InvariantCulture);
                    return true;
                }

                if (revertIfInvalid) box.Text = settings.AgentTaskTimeLimitSeconds.ToString(CultureInfo.InvariantCulture);
                return false;

            case nameof(WebChatPortBox):
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var webPort) &&
                    webPort is >= 1 and <= 65535 &&
                    webPort != settings.Port &&
                    webPort != _server.Port)
                {
                    if (settings.WebChatPort != webPort)
                    {
                        settings.WebChatPort = webPort;
                        _settingsService.Save();
                        UpdateWebChatServer();
                    }

                    return true;
                }

                if (revertIfInvalid) box.Text = settings.WebChatPort.ToString(CultureInfo.InvariantCulture);
                return false;
        }

        return false;
    }

    private void ModelsFolderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyModelsFolder(ModelsFolderBox.Text);
    }

    private void ApplyModelsFolder(string? text)
    {
        var settings = _settingsService.Settings;
        if (string.IsNullOrWhiteSpace(text))
        {
            ModelsFolderBox.Text = SettingsService.DisplayPath(settings.ModelsFolder);
            return;
        }

        // Relative entries ("Models", "Engines", "Resources", …) are next to the exe;
        // a full path points anywhere else. Settings keep the absolute form.
        var folder = SettingsService.ResolveRuntimePath(text);

        if (string.Equals(folder, settings.ModelsFolder, StringComparison.OrdinalIgnoreCase))
        {
            ModelsFolderBox.Text = SettingsService.DisplayPath(folder);
            return;
        }

        settings.ModelsFolder = folder;
        _settingsService.Save();
        ModelsFolderBox.Text = SettingsService.DisplayPath(folder);

        _ = RefreshModelsAsync();
        AppendLog("[app] Models folder changed. Restart the server to apply.");
    }

    private void EnginesFolderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyEnginesFolder(EnginesFolderBox.Text);
    }

    private void ApplyEnginesFolder(string? text)
    {
        var settings = _settingsService.Settings;
        if (string.IsNullOrWhiteSpace(text))
        {
            EnginesFolderBox.Text = SettingsService.DisplayPath(settings.EnginesFolder);
            return;
        }

        string folder;
        try
        {
            folder = SettingsService.ResolveRuntimePath(text);
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            EnginesFolderBox.Text = SettingsService.DisplayPath(settings.EnginesFolder);
            ShowSettingsError("Could not use that Engines folder: " + ex.Message);
            return;
        }

        if (string.Equals(folder, settings.EnginesFolder, StringComparison.OrdinalIgnoreCase))
        {
            EnginesFolderBox.Text = SettingsService.DisplayPath(folder);
            return;
        }

        settings.EnginesFolder = folder;
        _settingsService.Save();
        EnginesFolderBox.Text = SettingsService.DisplayPath(folder);
        RefreshEngineInstallUi();
        AppendLog("[app] Engines folder changed to \"" + folder + "\".");
    }

    private void ResourcesFolderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyResourcesFolder(ResourcesFolderBox.Text);
    }

    private void ApplyResourcesFolder(string? text)
    {
        var settings = _settingsService.Settings;
        if (string.IsNullOrWhiteSpace(text))
        {
            ResourcesFolderBox.Text = SettingsService.DisplayPath(settings.ResourcesFolder);
            return;
        }

        var folder = SettingsService.ResolveRuntimePath(text);

        if (string.Equals(folder, settings.ResourcesFolder, StringComparison.OrdinalIgnoreCase))
        {
            ResourcesFolderBox.Text = SettingsService.DisplayPath(folder);
            return;
        }

        settings.ResourcesFolder = folder;
        _settingsService.Save();
        ResourcesFolderBox.Text = SettingsService.DisplayPath(folder);

        // Reference material reloads immediately (no server restart needed).
        _ = Task.Run(() => _resources.ReloadAsync(folder, AppendLog));
    }

    private void TrainingFolderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyTrainingFolder(TrainingFolderBox.Text);
    }

    private void ApplyTrainingFolder(string? text)
    {
        var settings = _settingsService.Settings;
        if (string.IsNullOrWhiteSpace(text))
        {
            TrainingFolderBox.Text = SettingsService.DisplayPath(settings.TrainingFolder);
            return;
        }

        var folder = SettingsService.ResolveRuntimePath(text);

        if (string.Equals(folder, settings.TrainingFolder, StringComparison.OrdinalIgnoreCase))
        {
            TrainingFolderBox.Text = SettingsService.DisplayPath(folder);
            UpdateTrainingStatus(folder);
            return;
        }

        settings.TrainingFolder = folder;
        _settingsService.Save();
        SettingsService.EnsureTrainingFolder(folder);
        RebindTrainingStore(folder);
        TrainingFolderBox.Text = SettingsService.DisplayPath(folder);
        UpdateTrainingStatus(folder);
        AppendLog("[app] Training folder changed to \"" + folder + "\".");
    }

    private void LogFolderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyLogFolder(LogFolderBox.Text);
    }

    private void ApplyLogFolder(string? text)
    {
        var settings = _settingsService.Settings;
        if (string.IsNullOrWhiteSpace(text))
        {
            LogFolderBox.Text = SettingsService.DisplayPath(settings.LogFolder);
            return;
        }

        var folder = SettingsService.ResolveRuntimePath(text);

        if (string.Equals(folder, settings.LogFolder, StringComparison.OrdinalIgnoreCase))
        {
            LogFolderBox.Text = SettingsService.DisplayPath(folder);
            return;
        }

        settings.LogFolder = SettingsService.EnsureLogFolder(folder);
        _settingsService.Save();
        LogFolderBox.Text = SettingsService.DisplayPath(settings.LogFolder);
        AppendLog("[app] Log folder changed to \"" + settings.LogFolder + "\".");
    }

    private void RebindTrainingStore(string folder)
    {
        if (System.Windows.Application.Current is not App app) return;
        var store = app.RefreshTrainingStore(SettingsService.EnsureTrainingFolder(folder));
        _chatController.SetTrainingStore(store);
    }

    private void OpenTrainingFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = SettingsService.EnsureTrainingFolder(_settingsService.Settings.TrainingFolder);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog("[app] Could not open the Training folder: " + ex.Message);
        }

        UpdateTrainingStatus(folder);
    }

    private async void SelfTrainingStart_Click(object sender, RoutedEventArgs e) => await StartSelfTrainingAsync();

    private void SelfTrainingStop_Click(object sender, RoutedEventArgs e) => StopSelfTraining();

    private async Task StartSelfTrainingAsync()
    {
        if (_selfTrainingRunner is { IsRunning: true }) return;

        var store = (System.Windows.Application.Current as App)?.TrainingStore;
        var trainingRoot = SettingsService.EnsureTrainingFolder(_settingsService.Settings.TrainingFolder);
        var executor = new SelfTrainingExecutor(_settingsService, _server, store, modelNameForChat: GetModelNameForChat, log: AppendLog);
        var progress = new SelfTrainingProgressStore(trainingRoot, AppendLog);
        var runner = new SelfTrainingRunner(store, progress, executor.RunDrillAsync, AppendLog);
        _selfTrainingExecutor = executor;
        _selfTrainingRunner = runner;
        _selfTrainingCts = new CancellationTokenSource();

        SelfTrainingStartBtn.IsEnabled = false;
        SelfTrainingStopBtn.IsEnabled = true;
        SelfTrainingStatusText.Text = "Running...";
        AppendLog("[app] self-training: start");
        try
        {
            var summary = await runner.RunAsync(
                TrainingCurriculum.DefaultDrills,
                SelfTrainingSkipMasteredCheck.IsChecked == true,
                SelfTrainingAllowChangesCheck.IsChecked == true,
                _selfTrainingCts.Token);
            SelfTrainingStatusText.Text = summary.Describe();
        }
        catch (Exception ex)
        {
            AppendLog("[app] self-training failed: " + ex.Message);
            SelfTrainingStatusText.Text = "Failed: " + ex.Message;
        }
        finally
        {
            SelfTrainingStartBtn.IsEnabled = true;
            SelfTrainingStopBtn.IsEnabled = false;
            _selfTrainingCts?.Dispose();
            _selfTrainingCts = null;
        }
    }

    private void StopSelfTraining()
    {
        if (_selfTrainingRunner is not { IsRunning: true }) return;
        AppendLog("[app] self-training: stop requested");
        _selfTrainingCts?.Cancel();
        _selfTrainingExecutor?.Stop();
    }

    private void OnSelfTrainingCommand(string command)
    {
        switch (command.Trim().ToLowerInvariant())
        {
            case "start":
                _ = StartSelfTrainingAsync();
                break;
            case "stop":
                StopSelfTraining();
                _chatController.AddInfoMessage("Self-training stop requested.");
                break;
            default:
                var skills = (System.Windows.Application.Current as App)?.TrainingStore?.ReadSkills().Count ?? 0;
                _chatController.AddInfoMessage($"Self-training is {(_selfTrainingRunner is { IsRunning: true } ? "running" : "idle")}: {TrainingCurriculum.DefaultDrills.Count} generic drills, {skills} learned skill(s). Use /train start or /train stop.");
                break;
        }
    }

    private void ClearTrainingFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = SettingsService.EnsureTrainingFolder(_settingsService.Settings.TrainingFolder);
        var full = Path.GetFullPath(folder);
        var root = Path.GetPathRoot(full) ?? "";
        if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            AppendLog("[app] Refusing to clear a drive root as the Training folder.");
            return;
        }

        var confirm = MessageBox.Show(
            $"Delete everything inside the Training folder?\n\n{folder}",
            "Clear training folder",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }

            SettingsService.EnsureTrainingFolder(folder);
            RebindTrainingStore(folder);
            AppendLog("[app] Cleared the Training folder: " + folder);
        }
        catch (Exception ex)
        {
            AppendLog("[app] Could not clear the Training folder: " + ex.Message);
        }

        UpdateTrainingStatus(folder);
    }

    private void UpdateTrainingStatus(string? folder)
    {
        if (TrainingStatusText is null) return;
        var resolved = SettingsService.EnsureTrainingFolder(folder);
        var skills = CountTrainingEntries(Path.Combine(resolved, TrainingStore.SkillsFolderName));
        var reflections = CountTrainingEntries(Path.Combine(resolved, TrainingStore.ReflectionsFolderName));
        TrainingStatusText.Text = $"{skills} skills, {reflections} reflections";
    }

    private static int CountTrainingEntries(string folder)
    {
        try
        {
            return Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count()
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static int ImageGenProviderIndex(string? provider) =>
        (provider ?? "").Trim().ToLowerInvariant() switch
        {
            "" => 0,
            "comfyui" => 1,
            "openai" => 2,
            _ => -1
        };

    private static string ImageGenProviderId(int index) =>
        index switch
        {
            1 => "comfyui",
            2 => "openai",
            _ => "" // 0 = Off; -1 / out-of-range also maps to empty
        };

    private void UpdateImageGenUi()
    {
        var provider = (_settingsService.Settings.ImageGenProvider ?? "").Trim().ToLowerInvariant();
        var comfy = provider == "comfyui";
        var remote = provider == "openai";
        ImageGenComfyPanel.Visibility = comfy ? Visibility.Visible : Visibility.Collapsed;
        ImageGenRemotePanel.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ImageGenProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        if (ImageGenProviderCombo.SelectedIndex < 0) return;
        var settings = _settingsService.Settings;
        var provider = ImageGenProviderId(ImageGenProviderCombo.SelectedIndex);
        if (!string.Equals(provider, settings.ImageGenProvider, StringComparison.Ordinal))
        {
            settings.ImageGenProvider = provider;
            _settingsService.Save();
            ImageGenStatusText.Text = "Press Refresh for models, or type one.";
        }
        UpdateImageGenUi();
    }

    private void ImageGenBaseUrlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyImageGenBaseUrl(ImageGenBaseUrlBox.Text);
    }

    private void ApplyImageGenBaseUrl(string? text)
    {
        var settings = _settingsService.Settings;
        var normalized = RemoteModelService.NormalizeBaseUrl(text);
        if (normalized.Length == 0)
        {
            ImageGenBaseUrlBox.Text = settings.ImageGenBaseUrl ?? "";
            return;
        }
        if (!string.Equals(normalized, settings.ImageGenBaseUrl, StringComparison.Ordinal))
        {
            settings.ImageGenBaseUrl = normalized;
            _settingsService.Save();
        }
        ImageGenBaseUrlBox.Text = normalized;
    }

    private void PopulateImageGenModelCombo(List<string>? models, string? selectedModel)
    {
        ImageGenModelCombo.Items.Clear();
        if (models is not null)
        {
            foreach (var model in models)
            {
                if (!string.IsNullOrWhiteSpace(model)) ImageGenModelCombo.Items.Add(model);
            }
        }
        ImageGenModelCombo.Text = selectedModel ?? "";
    }

    private void ImageGenModelCombo_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyImageGenModel(ImageGenModelCombo.Text);
    }

    private void ApplyImageGenModel(string? text)
    {
        var settings = _settingsService.Settings;
        var model = (text ?? "").Trim();
        if (!string.Equals(model, settings.ImageGenModel, StringComparison.Ordinal))
        {
            settings.ImageGenModel = model;
            _settingsService.Save();
        }
        ImageGenModelCombo.Text = model;
    }

    /// <summary>Saves whatever is currently typed in the image-generation controls (used before Refresh/Test).</summary>
    private void ApplyImageGenControlsToSettings()
    {
        ApplyImageGenBaseUrl(ImageGenBaseUrlBox.Text);
        ApplyImageGenApiKey(CurrentImageGenApiKeyText());
        ApplyImageGenModel(ImageGenModelCombo.Text);
    }

    private void ImageGenRefreshModels_Click(object sender, RoutedEventArgs e) =>
        _ = RefreshImageGenModelsAsync(testOnly: false);

    private void ImageGenTest_Click(object sender, RoutedEventArgs e) =>
        _ = RefreshImageGenModelsAsync(testOnly: true);

    private async Task RefreshImageGenModelsAsync(bool testOnly)
    {
        if (_loadingSettings) return;
        ApplyImageGenControlsToSettings();

        var settings = _settingsService.Settings;
        ImageGenRefreshModelsBtn.IsEnabled = false;
        ImageGenTestBtn.IsEnabled = false;
        var providerName = ImageGenProviderCombo.SelectedItem as string ?? "OpenAI-compatible API";
        ImageGenStatusText.Text = $"Contacting {providerName}…";
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var plainKey = RemoteApiKeyProtector.Unprotect(settings.ImageGenApiKeyProtected);
            var baseUrl = string.IsNullOrWhiteSpace(settings.ImageGenBaseUrl)
                ? OpenAiImageProvider.DefaultBaseUrl
                : settings.ImageGenBaseUrl;
            var models = await RemoteModelService.FetchModelsAsync(
                baseUrl, plainKey, "Custom");
            stopwatch.Stop();

            settings.ImageGenModelCache = models;
            if (string.IsNullOrWhiteSpace(settings.ImageGenModel) && models.Count > 0)
            {
                settings.ImageGenModel =
                    models.FirstOrDefault(m => m.Contains("image", StringComparison.OrdinalIgnoreCase)) ??
                    models[0];
            }
            _settingsService.Save();
            PopulateImageGenModelCombo(models, settings.ImageGenModel);
            ImageGenStatusText.Text = testOnly
                ? $"OK: {models.Count} models in {stopwatch.ElapsedMilliseconds} ms."
                : $"Loaded {models.Count} models.";
            AppendLog($"[app] Image {(testOnly ? "connection test" : "model refresh")} OK: {models.Count} model(s) from {providerName} in {stopwatch.ElapsedMilliseconds} ms.");
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            ImageGenStatusText.Text = ex.Message;
            AppendLog($"[app] Image {(testOnly ? "connection test" : "model refresh")} failed: {ex.Message}");
        }
        finally
        {
            ImageGenRefreshModelsBtn.IsEnabled = true;
            ImageGenTestBtn.IsEnabled = true;
        }
    }

    private string CurrentImageGenApiKeyText() =>
        ImageGenApiKeyTextBox.Visibility == Visibility.Visible ? ImageGenApiKeyTextBox.Text : ImageGenApiKeyBox.Password;

    private void ApplyImageGenApiKey(string? plainKey)
    {
        var settings = _settingsService.Settings;
        var trimmed = (plainKey ?? "").Trim();
        var current = RemoteApiKeyProtector.Unprotect(settings.ImageGenApiKeyProtected);
        if (string.Equals(trimmed, current, StringComparison.Ordinal)) return;
        settings.ImageGenApiKeyProtected = RemoteApiKeyProtector.Protect(trimmed);
        _settingsService.Save();
        AppendLog(trimmed.Length == 0
            ? "[app] Image generation API key cleared."
            : "[app] Image generation API key saved (encrypted with Windows DPAPI for this user).");
    }

    private void ImageGenApiKeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyImageGenApiKey(ImageGenApiKeyBox.Password);
        ImageGenApiKeyTextBox.Text = ImageGenApiKeyBox.Password;
    }

    private void ImageGenApiKeyTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyImageGenApiKey(ImageGenApiKeyTextBox.Text);
        ImageGenApiKeyBox.Password = ImageGenApiKeyTextBox.Text;
    }

    private void ImageGenShowKeyCheck_Changed(object sender, RoutedEventArgs e)
    {
        var show = ImageGenShowKeyCheck.IsChecked == true;
        if (show)
        {
            ImageGenApiKeyTextBox.Text = ImageGenApiKeyBox.Password;
            ImageGenApiKeyTextBox.Visibility = Visibility.Visible;
            ImageGenApiKeyBox.Visibility = Visibility.Collapsed;
            ImageGenApiKeyTextBox.Focus();
            ImageGenApiKeyTextBox.SelectAll();
        }
        else
        {
            ImageGenApiKeyBox.Password = ImageGenApiKeyTextBox.Text;
            ImageGenApiKeyBox.Visibility = Visibility.Visible;
            ImageGenApiKeyTextBox.Visibility = Visibility.Collapsed;
        }
    }

    private void ComfyUiBaseUrlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var settings = _settingsService.Settings;
        var text = (ComfyUiBaseUrlBox.Text ?? "").Trim();
        if (text.Length == 0)
        {
            ComfyUiBaseUrlBox.Text = settings.ComfyUiBaseUrl ?? "";
            return;
        }
        if (!string.Equals(text, settings.ComfyUiBaseUrl, StringComparison.Ordinal))
        {
            settings.ComfyUiBaseUrl = text;
            _settingsService.Save();
        }
        ComfyUiBaseUrlBox.Text = text;
    }

    private void ComfyUiWorkflowPathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        ApplyComfyUiWorkflowPath(ComfyUiWorkflowPathBox.Text);
    }

    private void ComfyUiWorkflowBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select a ComfyUI API-format workflow JSON",
            Filter = "Workflow JSON (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true
        };

        try
        {
            var current = SettingsService.ResolveRuntimePath(
                string.IsNullOrWhiteSpace(ComfyUiWorkflowPathBox.Text)
                    ? _settingsService.Settings.ComfyUiWorkflowJsonPath
                    : ComfyUiWorkflowPathBox.Text);
            var dir = Path.GetDirectoryName(current);
            if (File.Exists(current) && !string.IsNullOrEmpty(dir)) dialog.InitialDirectory = dir;
        }
        catch
        {
            // Invalid typed path: open the dialog in its default folder.
        }

        if (dialog.ShowDialog(this) != true) return;
        ComfyUiWorkflowPathBox.Text = SettingsService.DisplayPath(dialog.FileName);
        ApplyComfyUiWorkflowPath(dialog.FileName);
    }

    private void ApplyComfyUiWorkflowPath(string? text)
    {
        var settings = _settingsService.Settings;
        var trimmed = (text ?? "").Trim().Trim('"');
        var resolved = "";
        if (trimmed.Length > 0)
        {
            try
            {
                resolved = SettingsService.ResolveRuntimePath(trimmed);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                ComfyUiWorkflowPathBox.Text = string.IsNullOrWhiteSpace(settings.ComfyUiWorkflowJsonPath)
                    ? ""
                    : SettingsService.DisplayPath(settings.ComfyUiWorkflowJsonPath);
                return;
            }
        }

        if (!string.Equals(resolved, settings.ComfyUiWorkflowJsonPath ?? "", StringComparison.OrdinalIgnoreCase))
        {
            settings.ComfyUiWorkflowJsonPath = resolved;
            _settingsService.Save();
        }
        ComfyUiWorkflowPathBox.Text = resolved.Length == 0 ? "" : SettingsService.DisplayPath(resolved);
    }

    private void SystemPromptBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        var settings = _settingsService.Settings;
        var prompt = SystemPromptBox.Text.Trim();
        if (string.Equals(prompt, settings.SystemPrompt ?? "", StringComparison.Ordinal)) return;

        settings.SystemPrompt = prompt;
        _settingsService.Save();
    }

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        var choice = ConfirmDialog.Ask(this, "Restore defaults",
                "Reset every setting created by this app to its default?\n\n" +
                "Approve (Enter) resets settings only: the engine, models folder, the auto-detected port for the engine, context, temperature, max tokens, " +
                "the AI source (back to Local engine; the remote API key/model are cleared), " +
                "system prompt, behavior checkboxes, theme and the quick chat hotkey (Ctrl+Shift+`). " +
                "It does NOT touch Windows permissions (no startup entry or firewall change and no admin prompt).\n\n" +
                "Everything (mouse only) also clears every permission Windows has given this app: the Windows startup entry, every " +
                "Windows Firewall rule for LocalAiServer (an admin prompt will appear for the firewall part), and the network chat " +
                "local CA certificate trusted in your certificate store (you will be asked to trust it again on next startup). " +
                "Tool actions will ask for confirmation again.",
                showEverything: true);
        if (choice == ConfirmResult.Deny)
        {
            return;
        }
        var clearPermissions = choice == ConfirmResult.Everything;

        if (_capturingHotkey)
        {
            _capturingHotkey = false;
            _hotkey?.Resume();
        }

        var settings = _settingsService.Settings;
        var defaults = new AppSettings();

        if (string.IsNullOrWhiteSpace(defaults.ModelsFolder))
        {
            defaults.ModelsFolder = SettingsService.ResolveRuntimePath(SettingsService.DefaultModelsFolderName);
        }

        if (string.IsNullOrWhiteSpace(defaults.EnginesFolder))
        {
            defaults.EnginesFolder = SettingsService.ResolveRuntimePath(SettingsService.DefaultEnginesFolderName);
        }

        if (string.IsNullOrWhiteSpace(defaults.ResourcesFolder))
        {
            defaults.ResourcesFolder = SettingsService.ResolveRuntimePath(SettingsService.DefaultResourcesFolderName);
        }

        defaults.TrainingFolder = SettingsService.ResolveRuntimePath(
            string.IsNullOrWhiteSpace(defaults.TrainingFolder) ? SettingsService.DefaultTrainingFolderName : defaults.TrainingFolder);

        var detected = EngineCatalog.Detect(defaults);
        var choices = EngineCatalog.SelectableEngines(detected);
        var recommended = EngineCatalog.RecommendEngine(choices, PcHardware.Detect())
                          ?? (detected.Count > 0 ? detected[0] : EngineKind.Basalt);
        defaults.EngineKind = recommended.ToString();
        defaults.Port = EngineCatalog.Get(defaults.EngineKindValue).DefaultPort;
        defaults.SystemPrompt = AppSettings.DefaultSystemPrompt;

        // Reset everything even if the default hotkey is currently unavailable: the
        // default is still saved and retried on next startup, and permission cleanup
        // must never be blocked by a hotkey conflict.
        if (_hotkey is not null &&
            !string.Equals(defaults.QuickChatHotkey, settings.QuickChatHotkey ?? "", StringComparison.OrdinalIgnoreCase) &&
            !_hotkey.TryApply(defaults.QuickChatHotkey, out var hotkeyError))
        {
            ShowSettingsError(hotkeyError +
                               "\n\nThe default hotkey was saved, but every other setting and all app permissions will still be reset.");
            _hotkey.TryApply("", out _);
        }

        settings.EngineKind = defaults.EngineKind;
        settings.BasaltExePath = defaults.BasaltExePath;
        settings.LlamaExePath = defaults.LlamaExePath;
        settings.StrataExePath = defaults.StrataExePath;
        settings.ModelsFolder = defaults.ModelsFolder;
        settings.EnginesFolder = defaults.EnginesFolder;
        settings.ResourcesFolder = defaults.ResourcesFolder;
        settings.TrainingFolder = SettingsService.EnsureTrainingFolder(defaults.TrainingFolder);
        settings.LogFolder = SettingsService.EnsureLogFolder(defaults.LogFolder);
        settings.ArtifactsFolder = SettingsService.ResolveRuntimePath(defaults.ArtifactsFolder);
        settings.LastModelPath = defaults.LastModelPath;
        settings.Port = defaults.Port;
        settings.ContextSize = defaults.ContextSize;
        settings.Temperature = defaults.Temperature;
        settings.MaxTokens = defaults.MaxTokens;
        settings.BasaltResidentBudgetGb = defaults.BasaltResidentBudgetGb;
        settings.BasaltKvFormat = defaults.BasaltKvFormat;
        settings.AgentTaskTimeLimitSeconds = defaults.AgentTaskTimeLimitSeconds;
        settings.ChatHistoryMessageLimit = defaults.ChatHistoryMessageLimit;
        settings.SystemPrompt = defaults.SystemPrompt;
        settings.RunAtStartup = defaults.RunAtStartup;
        settings.MinimizeToTrayOnMinimize = defaults.MinimizeToTrayOnMinimize;
        settings.MinimizeToTrayOnClose = defaults.MinimizeToTrayOnClose;
        settings.AlwaysOnTop = defaults.AlwaysOnTop;
        settings.BypassToolConfirmations = defaults.BypassToolConfirmations;
        settings.AutoCheckUpdatesOnStartup = defaults.AutoCheckUpdatesOnStartup;
        settings.WebChatEnabled = defaults.WebChatEnabled;
        settings.ExternalApiEnabled = defaults.ExternalApiEnabled;
        settings.WebChatLoopbackOnly = defaults.WebChatLoopbackOnly;
        settings.WebChatUseHttps = defaults.WebChatUseHttps;
        settings.LocalApiToken = defaults.LocalApiToken;
        settings.ComfyUiEnabled = defaults.ComfyUiEnabled;
        settings.ComfyUiBaseUrl = defaults.ComfyUiBaseUrl;
        settings.ComfyUiWorkflowJsonPath = defaults.ComfyUiWorkflowJsonPath;
        settings.ImageGenProvider = defaults.ImageGenProvider;
        settings.ImageGenBaseUrl = defaults.ImageGenBaseUrl;
        settings.ImageGenModel = defaults.ImageGenModel;
        settings.ImageGenModelCache = new List<string>(defaults.ImageGenModelCache);
        settings.ImageGenApiKeyProtected = defaults.ImageGenApiKeyProtected;
        settings.AllowBrowserPcRead = defaults.AllowBrowserPcRead;
        settings.WebChatPort = defaults.WebChatPort;
        settings.QuickChatHotkey = defaults.QuickChatHotkey;
        settings.Theme = defaults.Theme;
        settings.AiSource = defaults.AiSource;
        settings.RemoteProvider = defaults.RemoteProvider;
        settings.RemoteBaseUrl = defaults.RemoteBaseUrl;
        settings.RemoteApiKeyProtected = defaults.RemoteApiKeyProtected;
        settings.RemoteModel = defaults.RemoteModel;
        settings.RemoteModelCache = new List<string>(defaults.RemoteModelCache);
        settings.SpeakReplies = defaults.SpeakReplies;
        settings.VisionMode = defaults.VisionMode;
        settings.VisionOverviewMaxSide = defaults.VisionOverviewMaxSide;

        _currentHotkey = defaults.QuickChatHotkey;

        _settingsService.Save();

        if (clearPermissions)
        {
            StartupManager.Apply(settings.RunAtStartup);

            // Clear the permissions Windows has given this app: the startup entry is
            // removed by the Apply above (RunAtStartup resets to off); now remove its
            // Windows Firewall rules as well (best effort, needs an admin prompt).
            try
            {
                RemoveAppFirewallRulesElevated();
                AppendLog("[app] Requested removal of this app's Windows Firewall rules (approve the admin prompt).");
            }
            catch (Exception ex)
            {
                AppendLog("[app] Could not remove the Windows Firewall rules: " + ex.Message +
                          " (if you cancelled the admin prompt, remove the 'LocalAiServer Network Chat' / LocalAiServer.exe rules manually in Windows Firewall).");
            }

            // Also clear the trusted network chat local CA (Root store entry and persisted
            // key/cert files) so it must be generated and trusted again on next startup.
            // Keep the one-time trust flag set so this session does not immediately re-add it.
            _localCaTrustChecked = true;
            _webChat.Stop();
            try
            {
                if (LocalCertificateAuthority.ClearDefaultForCurrentUser(out var caError))
                {
                    AppendLog("[app] Cleared the trusted network chat local CA; it will be asked to be trusted again on next startup.");
                }
                else
                {
                    AppendLog("[app] Could not completely clear the network chat local CA: " + caError +
                              " (remove the 'Local AI Server Local CA' certificate manually from the current user's Trusted Root Certification Authorities store).");
                }
            }
            catch (Exception ex)
            {
                AppendLog("[app] Could not clear the network chat local CA: " + ex.Message);
            }
        }

        LoadSettingsIntoPanel();
        RefreshEngineInstallUi();
        _ = RefreshModelsAsync();
        UpdateServerUi();
        // After clearing the trusted CA, do not restart the HTTPS listener/CA in this
        // session (the trust flag suppresses re-trusting); leave it stopped until next startup.
        if (clearPermissions) UpdateWebChatUi(); else UpdateWebChatServer();
        _ = Task.Run(() => _resources.ReloadAsync(settings.ResourcesFolder, AppendLog));
        AppendLog(clearPermissions
            ? "[app] Settings restored to defaults and Windows permissions cleared. Restart the server to apply server changes."
            : "[app] Settings restored to defaults (Windows permissions were not changed). Restart the server to apply server changes.");
    }

    private static bool TryParseSettingsDouble(string text, out double value)
    {
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out value)
               || double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private void ShowSettingsError(string message)
    {
        MessageBox.Show(this, message, "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------------------------------------------------------------------
    // Composer / attachments: window-level file drops.
    // Drops on the chat area are handled by the ChatView itself; this covers
    // the rest of the window (header/menu) and forwards to the same controller.
    // ---------------------------------------------------------------------

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        var hasFiles = _chatController.IsChatAvailable && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        MainChatView.SetDragHighlight(hasFiles);
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e) => MainChatView.SetDragHighlight(false);

    private void Window_Drop(object sender, DragEventArgs e)
    {
        MainChatView.SetDragHighlight(false);

        if (!_chatController.IsChatAvailable) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;

        foreach (var path in paths)
        {
            _chatController.AttachFile(path, showErrors: true);
        }

        e.Handled = true;
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private void AppendLog(string line)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => AppendLog(line)));
            return;
        }

        // Basalt can emit hundreds of near-identical warnings while loading;
        // collapse consecutive repeats so the log stays readable.
        var key = LogKey(line);
        if (string.Equals(key, _lastLogKey, StringComparison.Ordinal))
        {
            _dupLogCount++;
            return;
        }

        FlushLogSummary();
        _lastLogKey = key;
        _dupLogCount = 0;

        // All lines pass through the single condenser before reaching the queue; it
        // coalesces progress/similar lines and emits the same "... suppressed" convention.
        var condensed = _logCondenser.Process(line);
        if (condensed is not null) QueueLogLine(condensed);
    }

    private void FlushLogSummary()
    {
        if (_dupLogCount <= 0) return;
        QueueLogLine($"    ... ({_dupLogCount} similar lines suppressed)");
        _dupLogCount = 0;
    }

    /// <summary>Emits any pending condenser summaries (repeat/progress/coalesce) into the queue.</summary>
    private void FlushLogCondenser()
    {
        FlushLogSummary();
        foreach (var line in _logCondenser.Flush())
        {
            if (!string.IsNullOrEmpty(line)) QueueLogLine(line);
        }
        _lastLogKey = null;
    }

    private void QueueLogLine(string line)
    {
        if (line.Length > MaxLogLineChars) line = line[..MaxLogLineChars] + "…[truncated]";
        _pendingLog.Add(line);
        _pendingLogChars += line.Length + Environment.NewLine.Length;
        // Bound the not-yet-drained queue by both line count and total characters,
        // so a burst queued while the UI is busy cannot grow without limit before
        // the next drain (oldest queued lines drop first, like a circular log).
        while (_pendingLog.Count > 1 &&
               (_pendingLog.Count > MaxPendingLogLines || _pendingLogChars > MaxPendingLogChars))
        {
            _pendingLogChars -= _pendingLog[0].Length + Environment.NewLine.Length;
            _pendingLog.RemoveAt(0);
        }
        if (_pendingLogChars < 0) _pendingLogChars = 0;
        if (!_logTimer.IsEnabled) _logTimer.Start();
    }

    private void FlushPendingLog()
    {
        _logTimer.Stop();

        if (_pendingLog.Count == 0) return;

        var batch = new StringBuilder();
        foreach (var line in _pendingLog)
        {
            batch.Append(line).Append(Environment.NewLine);
        }
        _pendingLog.Clear();
        _pendingLogChars = 0;

        var text = batch.ToString();
        _logText += text;
        if (_logText.Length > MaxLogLength) _logText = TrimLogText(_logText);

        // The single shared Status view receives the same live batches whether it is
        // docked in the menu tab or hosted in the pop-out window.
        _statusView.AppendLogBatch(text);

        // The expanded log is a second full buffer: only keep it in step while it
        // is actually visible (ExpandLog_Click re-syncs it from _logText when shown).
        if (LogOverlay.Visibility == Visibility.Visible)
        {
            LogBoxBig.AppendText(text);
            _logBigChars += text.Length;
            if (_logBigChars > MaxLogLength)
            {
                var trimmed = TrimLogText(LogBoxBig.Text);
                LogBoxBig.Text = trimmed;
                _logBigChars = trimmed.Length;
            }
            LogBoxBig.ScrollToEnd();
        }
    }

    private static string TrimLogText(string text)
    {
        var start = Math.Max(0, text.Length - MaxLogTrimKeepChars);
        // Don't split a surrogate pair at the cut; skip its trailing low surrogate.
        if (start < text.Length && char.IsLowSurrogate(text[start])) start++;
        return text[start..];
    }

    private static string LogKey(string line)
    {
        var match = LogTimestampRegex.Match(line);
        var rest = match.Success ? line[match.Length..] : line;

        // e.g. hundreds of "model has unused tensor blk.N...." warnings during load
        if (rest.StartsWith("model has unused tensor", StringComparison.OrdinalIgnoreCase))
        {
            return "model has unused tensor ...";
        }

        return rest;
    }

    private void ExpandLog_Click(object sender, RoutedEventArgs e)
    {
        // Drain any just-queued lines first, then mirror the canonical log in one copy.
        FlushPendingLog();
        LogOverlay.Visibility = Visibility.Visible;
        LogBoxBig.Text = _logText;
        _logBigChars = _logText.Length;
        LogBoxBig.ScrollToEnd();
        LogBoxBig.Focus();
    }

    /// <summary>Full system-log text for the /export log command (flush pending lines, keep Status log synced).</summary>
    private string BuildSystemLogExportForCommand()
    {
        FlushLogCondenser();
        FlushPendingLog();
        if (_statusView is not null) _statusView.SetLogText(_logText);
        return _statusView?.BuildSystemLogExportText() ?? _logText;
    }

    private string DefaultLogExportDirectory()
    {
        try
        {
            var folder = SettingsService.EnsureLogFolder(_settingsService.Settings.LogFolder);
            if (Directory.Exists(folder)) return folder;
        }
        catch { /* fall back to the desktop */ }
        return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
    }

    private void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export server log",
            Filter = "Log files|*.log|Text files|*.txt|All files|*.*",
            FileName = AppInfo.SystemLogExportFileName,
            InitialDirectory = DefaultLogExportDirectory()
        };

        if (dialog.ShowDialog(this) != true) return;

        try
        {
            // Release pending condenser summaries and include any lines batched in
            // the last 120 ms, as before batching.
            FlushLogCondenser();
            FlushPendingLog();
            File.WriteAllText(dialog.FileName, _logText);
            AppendLog($"[app] Log exported to {dialog.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CollapseLog_Click(object sender, RoutedEventArgs e)
    {
        LogOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        // The quick-chat hotkey capture button handles its own Esc (cancels capture).
        if (_capturingHotkey) return;

        if (LogOverlay.Visibility == Visibility.Visible)
        {
            LogOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        // A dropdown consumes the first Esc to close itself before the page closes.
        if (ThemeCombo.IsDropDownOpen || AiSourceCombo.IsDropDownOpen ||
            RemoteProviderCombo.IsDropDownOpen || RemoteModelCombo.IsDropDownOpen ||
            EngineCombo.IsDropDownOpen || ModelCombo.IsDropDownOpen)
        {
            return;
        }

        if (_activeMenuPage == MenuPage.None)
        {
            var hadPendingPage = _pendingMenuPage != MenuPage.None;
            if (hadPendingPage) CancelPendingPanelShow();

            if (MenuPanel.Visibility == Visibility.Visible && !_menuClosing)
            {
                CloseMenuAndSettings();
                e.Handled = true;
            }
            else if (hadPendingPage)
            {
                e.Handled = true;
            }

            return;
        }

        e.Handled = true;
        switch (_activeMenuPage)
        {
            case MenuPage.Settings: CloseSettings_Click(this, e); break;
            case MenuPage.Status: CloseStatusPanel(); break;
            case MenuPage.Ai: CloseAi_Click(this, e); break;
            case MenuPage.About: CloseAbout_Click(this, e); break;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "?";
        double gb = bytes / 1024d / 1024d / 1024d;
        if (gb >= 1) return $"{gb:0.0} GB";
        double mb = bytes / 1024d / 1024d;
        return $"{mb:0} MB";
    }
}
