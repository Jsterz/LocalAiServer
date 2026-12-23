using System;
using System.IO;
using System.Threading;
using System.Windows;
using LocalAiServer.Models;
using LocalAiServer.Services;

namespace LocalAiServer;

public partial class App
{
    private const string SingleInstanceMutexName = @"Local\LocalAiServer.SingleInstance";

    private Mutex? _singleInstanceMutex;
    private SettingsService? _settings;
    private EngineServerManager? _server;
    private TrainingStore? _training;

    public SettingsService SettingsService => _settings!;

    public EngineServerManager Server => _server!;

    public TrainingStore TrainingStore => _training!;

    public TrainingStore RefreshTrainingStore(string folder)
    {
        _training = new TrainingStore(
            folder,
            log: message => System.Diagnostics.Trace.WriteLine(message));
        return _training;
    }

    public TrayIcon? Tray { get; private set; }

    public AppSettings? CurrentSettings => _settings?.Settings;

    public MainWindow? Shell { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // One instance at a time: a second launch exits before touching settings,
        // the tray, or the engine ports the first instance is using.
        if (!TryAcquireSingleInstance())
        {
            System.Windows.MessageBox.Show(
                "Local AI Server is already running. Look for its window or tray icon.",
                "Local AI Server",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);

        ShutdownMode = ShutdownMode.OnMainWindowClose;

        DispatcherUnhandledException += (_, args) =>
        {
            // Before the shell exists there is no window to keep alive, and
            // ShutdownMode.OnMainWindowClose would leave a windowless process running
            // that also holds the single-instance mutex. Report and exit instead.
            if (MainWindow is null)
            {
                System.Windows.MessageBox.Show(
                    args.Exception.Message + Environment.NewLine + Environment.NewLine +
                    "The window could not be opened, so the app will now close.",
                    "Local AI Server",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                args.Handled = true;
                Shutdown(1);
                return;
            }

            System.Windows.MessageBox.Show(
                args.Exception.Message,
                "Local AI Server",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        try
        {
            _settings = new SettingsService();
            var settings = _settings.Load();
            var trainingRoot = SettingsService.EnsureTrainingFolder(settings.TrainingFolder);
            _training = new TrainingStore(
                trainingRoot,
                log: message => System.Diagnostics.Trace.WriteLine(message));
            _training.RunGc();
            ThemeManager.Apply(settings.Theme);
            _server = new EngineServerManager();

            StartupManager.Apply(settings.RunAtStartup);

            Shell = new MainWindow(_settings, _server);
            MainWindow = Shell;

            Tray = new TrayIcon();
            Tray.SetRemoteMode(_settings.Settings.IsRemoteMode);
            Tray.OpenRequested += () => Dispatcher.BeginInvoke(new Action(() => Shell?.ShowFromTray()));
            Tray.QuickChatToggleRequested += () => Dispatcher.BeginInvoke(new Action(() => Shell?.ToggleQuickChat()));
            Tray.ExitRequested += () => Dispatcher.BeginInvoke(new Action(ExitApplication));
            Tray.StartServerRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = Shell?.StartServerFromTrayAsync()));
            Tray.StopServerRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = Shell?.StopServerFromTrayAsync()));

            _server.StateChanged += (_, state) =>
                Dispatcher.BeginInvoke(new Action(() => Tray?.SetStatus(state)));

            Shell.Show();
        }
        catch (Exception ex)
        {
            // A failure before the window is visible used to be swallowed by the
            // handler above, leaving a windowless process that blocked the next launch.
            var logPath = Path.Combine(AppContext.BaseDirectory, "startup-error.log");
            try
            {
                File.WriteAllText(
                    logPath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{ex.StackTrace}{Environment.NewLine}");
            }
            catch
            {
                // Best effort only; the message box below still reports the failure.
            }

            System.Windows.MessageBox.Show(
                "Local AI Server could not start." + Environment.NewLine + Environment.NewLine +
                ex.Message + Environment.NewLine + Environment.NewLine +
                "Details were written to:" + Environment.NewLine + logPath,
                "Local AI Server",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            Shutdown(1);
            return;
        }
    }

    private bool TryAcquireSingleInstance()
    {
        bool createdNew;
        try
        {
            // An existing (even abandoned) named mutex means another instance ran:
            // AbandonedMutexException is only thrown by WaitOne, not by this constructor.
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // The named mutex exists but cannot be opened (e.g. another session/user owns it).
            return false;
        }

        if (createdNew) return true;

        _singleInstanceMutex.Dispose();
        _singleInstanceMutex = null;
        return false;
    }

    public void ExitApplication()
    {
        try
        {
            Shell?.ForceClose();
        }
        catch
        {
            // Ignore errors while tearing down.
        }

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Agent sandbox: stop every process the AI started (apps, browsers, opened
        // files, games, command shells) before the app exits.
        try { AgentProcessTracker.KillAll(); } catch { /* best effort on exit */ }
        Tray?.Dispose();
        _server?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
