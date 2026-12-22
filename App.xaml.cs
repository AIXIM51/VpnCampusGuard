using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Diagnostics;
using System.IO;
using VpnCampusGuard.Themes;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Core;
using VpnCampusGuard.Native;
using VpnCampusGuard.Services;
using VpnCampusGuard.Tray;
using VpnCampusGuard.ViewModels;
using VpnCampusGuard.Views;
using WinForms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace VpnCampusGuard;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var app = new App();
        if (App.HasArgument(args, "--watchdog"))
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        else
            app.InitializeComponent();
        app.Run();
    }
}

public partial class App : WpfApplication
{
    private readonly Lazy<(ConfigStore Store, GuardLogger Logger)> _logs = new(() =>
    {
        var paths = AppPaths.Current;
        var store = new ConfigStore(paths);
        return (store, new GuardLogger(paths));
    });
    private readonly CrashLogger _crashLogger;
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstance;
    private ProcessWatchdogService? _watchdog;
    private CancellationTokenSource? _watchdogSessionEnding;
    private IGuardCoordinator? _coordinator;
    private TrayIconManager? _trayIconManager;
    private FloatingStatusViewModel? _floatingViewModel;
    private FloatingStatusWindow? _floatingWindow;
    private ForegroundWindowWatcher? _foregroundWatcher;
    private DispatcherTimer? _autoHideDebounce;
    private int _autoHideRefreshQueued;
    private MainWindowViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private SettingsWindow? _settingsWindow;
    private SettingsSection? _lastSettingsSection;
    private OnboardingWindow? _onboardingWindow;
    private UpdateService? _updateService;
    private UpdateDialogWindow? _updateWindow;
    private UpdateReleaseInfo? _availableUpdate;
    private UpdateSettings? _availableUpdateSettings;
    private bool _startMinimized;
    private readonly CancellationTokenSource _updateShutdown = new();
    private CancellationTokenSource? _updateCheck;
    private bool _updateCheckIsManual;
    private Task _updateCleanup = Task.CompletedTask;
    private bool _completingOnboarding;
    private bool _isShuttingDown;

    public App()
    {
        _crashLogger = new CrashLogger(() => (_logs.Value.Store.Paths, _logs.Value.Logger));
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    internal static bool HasArgument(string[] args, string flag) =>
        args.Contains(flag, StringComparer.OrdinalIgnoreCase);

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (HasArgument(e.Args, "--watchdog"))
        {
            using var ending = new CancellationTokenSource();
            _watchdogSessionEnding = ending;
            try { await ProcessWatchdogService.RunWatchdogAsync(e.Args, _logs.Value.Logger, ending.Token); }
            catch (Exception ex) { _crashLogger.Write("Watchdog", ex, terminating: true); }
            finally { _watchdogSessionEnding = null; }
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        bool startMinimized = e.Args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)
            || a.Equals("/minimized", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--recovered", StringComparison.OrdinalIgnoreCase));
        _startMinimized = startMinimized;

        _singleInstanceMutex = new Mutex(false, ProcessWatchdogService.SingleInstanceMutexName);
        _ownsSingleInstance = ProcessWatchdogService.TryAcquire(_singleInstanceMutex);
        if (!_ownsSingleInstance)
        {
            if (!startMinimized)
                WpfMessageBox.Show(
                    "“VPN 与专门网络互斥卫士”已在后台运行，请查看任务栏右下角托盘图标或状态悬浮窗。",
                    "VpnCampusGuard",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        try
        {
            RegisterWindowCommands();
            var (store, logger) = _logs.Value;
            _watchdog = new ProcessWatchdogService(logger, e.Args);
            _coordinator = new GuardCoordinator(store, logger, _watchdog);
            await _coordinator.StartAsync();
            if (_isShuttingDown)
                return;
            ThemeManager.Apply(_coordinator.CurrentConfig.ThemeMode);

            _floatingViewModel = new FloatingStatusViewModel();
            _floatingWindow = new FloatingStatusWindow(_floatingViewModel);
            var floatingHandle = new WindowInteropHelper(_floatingWindow).EnsureHandle();
            _floatingWindow.InitializePlacement(_coordinator.CurrentConfig.FloatingWindow);
            _coordinator.SetFloatingWindowHandle(floatingHandle);

            _mainViewModel = new MainWindowViewModel(
                _coordinator,
                resetFloatingPositionAction: () => _floatingWindow.ResetToDefaultCorner(notifyPersist: true),
                setFloatingVisibleAction: visible => _ = UpdatePreferenceAsync(cfg => cfg.FloatingWindow.IsVisible = visible),
                setFloatingLockedAction: locked => _ = UpdatePreferenceAsync(cfg => cfg.FloatingWindow.IsLockedClickThrough = locked),
                setFloatingMiniMascotModeAction: SetMiniMascotMode,
                setMascotBubbleEnabledAction: SetMascotBubbleEnabled,
                previewFloatingOpacityAction: opacity => _floatingWindow.PreviewOpacity(opacity));
            _mainWindow = new MainWindow(_mainViewModel);

            _trayIconManager = new TrayIconManager();
            _updateService = new UpdateService(store.Paths, logger: logger);
            WireEvents();
            StartAutoHideWatcher();

            var initialSnapshot = _coordinator.CurrentSnapshot;
            var initialConfig = _coordinator.CurrentConfig;
            _mainViewModel.ApplySnapshot(initialSnapshot);
            _mainViewModel.ReloadLogs();
            _floatingWindow.ApplyConfigAndSnapshot(initialSnapshot, initialConfig);
            _trayIconManager.UpdateState(initialSnapshot, initialConfig, _floatingWindow.IsVisible);

            if (OnboardingPolicy.ShouldAutoShowOnboarding(initialConfig, startMinimized))
            {
                OpenOnboarding(resetToFirst: true);
            }
            else if (!startMinimized && !OnboardingPolicy.HasValidSpecialNetworkRule(initialConfig))
            {
                _mainWindow.ShowAndActivate();
            }
            var currentExe = Environment.ProcessPath;
            _updateCleanup = Task.Run(() => UpdateInstaller.CleanupStaleArtifacts(store.Paths, currentExe));
            if (initialConfig.Update.AutoCheckOnStartup)
                _ = CheckForUpdatesAfterStartupAsync();
        }
        catch (Exception ex)
        {
            if (_isShuttingDown)
                return;
            StopAutoHideWatcher();
            _crashLogger.Write("Startup", ex, terminating: true);
            if (!startMinimized)
                WpfMessageBox.Show(
                    $"启动 VpnCampusGuard 失败：\n{ex.Message}",
                    "启动错误",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            Environment.Exit(1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        StopAutoHideWatcher();
        _crashLogger.Write("DispatcherUnhandledException", e.Exception, terminating: true);
        Environment.Exit(1);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        _crashLogger.Write("AppDomain.UnhandledException", e.ExceptionObject, e.IsTerminating);

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        _crashLogger.Write("TaskScheduler.UnobservedTaskException", e.Exception, terminating: false);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _watchdog?.SignalGracefulExit();
        _watchdogSessionEnding?.Cancel();
        _isShuttingDown = true;
        _updateShutdown.Cancel();
        StopAutoHideWatcher();
        try { _coordinator?.StopAsync().Wait(TimeSpan.FromSeconds(3)); }
        catch { }
        base.OnSessionEnding(e);
    }

    private static void RegisterWindowCommands()
    {
        static void Register(RoutedCommand command, Action<Window> action) =>
            CommandManager.RegisterClassCommandBinding(typeof(Window),
                new CommandBinding(command, (sender, _) => action((Window)sender)));

        Register(SystemCommands.CloseWindowCommand, window => window.Close());
        Register(SystemCommands.MaximizeWindowCommand, SystemCommands.MaximizeWindow);
        Register(SystemCommands.MinimizeWindowCommand, SystemCommands.MinimizeWindow);
        Register(SystemCommands.RestoreWindowCommand, SystemCommands.RestoreWindow);
    }

    private void StartAutoHideWatcher()
    {
        _autoHideDebounce = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _autoHideDebounce.Tick += OnAutoHideDebounceTick;
        _foregroundWatcher = new ForegroundWindowWatcher(ScheduleAutoHideRefresh);
        if (_floatingWindow is not null) _floatingWindow.LocationChanged += OnAutoHideWindowChanged;
        if (_mainWindow is not null) _mainWindow.Activated += OnAutoHideWindowChanged;
    }

    private void OnAutoHideWindowChanged(object? sender, EventArgs e) => ScheduleAutoHideRefresh();

    private void ScheduleAutoHideRefresh()
    {
        if (_isShuttingDown || _autoHideDebounce is not { } timer)
            return;
        timer.Stop();
        timer.Start();
    }

    private void OnAutoHideDebounceTick(object? sender, EventArgs e)
    {
        _autoHideDebounce?.Stop();
        if (_isShuttingDown || _coordinator is not { } coordinator)
            return;
        if (Interlocked.Exchange(ref _autoHideRefreshQueued, 1) != 0)
            return;
        _ = Task.Run(() =>
        {
            try
            {
                if (!_isShuttingDown)
                    coordinator.RefreshAutoHideState();
            }
            catch
            {
                // 退出或窗口句柄瞬时失效时静默忽略
            }
            finally
            {
                Volatile.Write(ref _autoHideRefreshQueued, 0);
            }
        });
    }

    private void StopAutoHideWatcher()
    {
        if (_floatingWindow is not null) _floatingWindow.LocationChanged -= OnAutoHideWindowChanged;
        if (_mainWindow is not null) _mainWindow.Activated -= OnAutoHideWindowChanged;
        _foregroundWatcher?.Dispose();
        _foregroundWatcher = null;
        if (_autoHideDebounce is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnAutoHideDebounceTick;
            _autoHideDebounce = null;
        }
    }

    private void WireEvents()
    {
        if (_coordinator is null || _floatingWindow is null || _mainWindow is null || _trayIconManager is null || _mainViewModel is null)
        {
            return;
        }

        _coordinator.StateChanged += OnCoordinatorStateChanged;
        _coordinator.LogAdded += OnCoordinatorLogAdded;

        _floatingWindow.OpenMainWindowRequested += () => _mainWindow.ShowAndActivate();
        _floatingWindow.CloseVpnNowRequested += () => _ = HandleManualCloseVpnAsync();
        _floatingWindow.ResolveWiredCloseRequested += () => _ = HandleResolveWiredLinkDownAsync(true);
        _floatingWindow.ResolveWiredKeepRequested += () => _ = HandleResolveWiredLinkDownAsync(false);
        _floatingWindow.UnlockNetworkRequested += () => _ = HandleEmergencyUnlockNetworkAsync();
        _floatingWindow.PauseMonitoringRequested += duration => _coordinator.PauseMonitoring(duration);
        _floatingWindow.CustomPositionChanged += (left, top) => _ = UpdatePreferenceAsync(cfg =>
        {
            cfg.FloatingWindow.CustomLeft = left;
            cfg.FloatingWindow.CustomTop = top;
        });
        _floatingWindow.LockStateToggleRequested += locked => _ = UpdatePreferenceAsync(cfg => cfg.FloatingWindow.IsLockedClickThrough = locked);
        _floatingWindow.MiniMascotModeToggleRequested += SetMiniMascotMode;
        _floatingWindow.MascotBubbleToggleRequested += SetMascotBubbleEnabled;
        _floatingWindow.HideRequested += () => _ = UpdatePreferenceAsync(cfg => cfg.FloatingWindow.IsVisible = false);

        _trayIconManager.OpenMainWindowRequested += () => _mainWindow.ShowAndActivate();
        _trayIconManager.OpenSettingsRequested += () => OpenSettings();
        _mainViewModel.OpenSettingsRequested += OpenSettings;
        _mainViewModel.CheckForUpdatesRequested += () => CheckForUpdatesAsync(isManual: true);
        _mainViewModel.ShowUpdateRequested += () => ShowAvailableUpdate(useCurrentPreferences: true);
        _trayIconManager.CheckForUpdatesRequested += () =>
        {
            if (_availableUpdate is not null) ShowAvailableUpdate(useCurrentPreferences: true, fromTray: true);
            else _ = CheckForUpdatesAsync(isManual: true, fromTray: true);
        };
        _mainViewModel.OpenOnboardingRequested += () => OpenOnboarding(resetToFirst: true);
        _trayIconManager.OpenOnboardingRequested += () => OpenOnboarding(resetToFirst: true);
        _trayIconManager.ToggleFloatingWindowRequested += () => _ = UpdatePreferenceAsync(cfg =>
            cfg.FloatingWindow.IsVisible = !cfg.FloatingWindow.IsVisible);
        _trayIconManager.ToggleLockFloatingRequested += locked => _ = UpdatePreferenceAsync(cfg =>
            cfg.FloatingWindow.IsLockedClickThrough = locked);
        _trayIconManager.ToggleMiniMascotModeRequested += SetMiniMascotMode;
        _trayIconManager.ToggleMascotBubbleRequested += SetMascotBubbleEnabled;
        _trayIconManager.ThemeChangeRequested += _mainViewModel.ChangeTheme;
        _trayIconManager.ConflictModeChangeRequested += mode => _ = UpdatePreferenceAsync(cfg =>
            cfg.ConflictMode = mode, syncConflict: true);
        _trayIconManager.PauseMonitoringRequested += duration => _coordinator.PauseMonitoring(duration);
        _trayIconManager.ResumeMonitoringRequested += () => _coordinator.ResumeMonitoring();
        _trayIconManager.EmergencyClearProxyRequested += () => _ = HandleEmergencyClearProxyAsync();
        _trayIconManager.EmergencyUnlockNetworkRequested += () => _ = HandleEmergencyUnlockNetworkAsync();
        _trayIconManager.AutoStartToggleRequested += enabled => _ = HandleAutoStartToggleAsync(enabled);
        _trayIconManager.ExitRequested += () => _ = ShutdownGracefullyAsync();
    }

    private async Task CheckForUpdatesAfterStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), _updateShutdown.Token);
            if (_coordinator?.CurrentConfig.Update.AutoCheckOnStartup == true && _availableUpdate is null)
                await CheckForUpdatesAsync(isManual: false);
        }
        catch (OperationCanceledException) when (_updateShutdown.IsCancellationRequested) { }
    }

    private async Task CheckForUpdatesAsync(bool isManual, bool fromTray = false)
    {
        if (_isShuttingDown || _coordinator is not { } coordinator || _updateService is not { } service
            || _mainViewModel is not { } main)
            return;
        if (isManual && _updateWindow is not null)
        {
            _updateWindow.ShowAtCenter(_settingsWindow?.IsVisible == true ? _settingsWindow : _mainWindow);
            return;
        }
        if (_updateCheck is not null && (!isManual || _updateCheckIsManual))
            return;

        UpdateSettings settings = coordinator.CurrentConfig.Update;
        if (isManual && !main.TryGetUpdateSettings(out settings, out var error))
        {
            main.UpdateStatusText = error!;
            if (fromTray) _trayIconManager?.ShowBalloon("无法检查更新", error!, WinForms.ToolTipIcon.Warning);
            return;
        }

        _updateCheck?.Cancel();
        using var check = CancellationTokenSource.CreateLinkedTokenSource(_updateShutdown.Token);
        _updateCheck = check;
        _updateCheckIsManual = isManual;
        main.IsCheckingForUpdates = isManual;
        if (isManual) main.UpdateStatusText = "正在检查新版本…";
        try
        {
            var result = await service.CheckForUpdateAsync(settings, isManual, check.Token);
            if (check.IsCancellationRequested)
                return;
            if (result.Release is { } release)
            {
                // 静默检查可能在用户保存“跳过此版本”之前已经发出。
                var latest = coordinator.CurrentConfig.Update;
                if (!isManual && (!latest.AutoCheckOnStartup || release.IsPrerelease && !latest.IncludePrerelease
                    || latest.SkippedVersion is not null && string.Equals(AppVersionInfo.NormalizeVersion(latest.SkippedVersion),
                        AppVersionInfo.NormalizeVersion(release.TagName), StringComparison.OrdinalIgnoreCase)))
                    return;
                SetAvailableUpdate(release, settings);
                if (isManual || (!_startMinimized && _onboardingWindow?.IsVisible != true
                    && !coordinator.CurrentSnapshot.IsAutoHiddenByApp))
                    ShowAvailableUpdate();
            }
            else if (result.Status == UpdateCheckStatus.UpToDate)
                SetAvailableUpdate(null, null);

            if (isManual || result.Status is UpdateCheckStatus.Available or UpdateCheckStatus.UpToDate)
                main.UpdateStatusText = result.Message;

            if (fromTray && result.Status != UpdateCheckStatus.Available)
                _trayIconManager?.ShowBalloon("软件更新", result.Message,
                    result.Status == UpdateCheckStatus.Failed ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (check.IsCancellationRequested)
                return;
            _logs.Value.Logger.Write(LogSeverity.Warning, "软件更新", "检查更新未完成。", ex.Message);
            if (isManual)
            {
                main.UpdateStatusText = "检查更新没能完成，请稍后再试。";
                if (fromTray) _trayIconManager?.ShowBalloon("软件更新", main.UpdateStatusText, WinForms.ToolTipIcon.Warning);
            }
        }
        finally
        {
            if (ReferenceEquals(_updateCheck, check))
            {
                _updateCheck = null;
                main.IsCheckingForUpdates = false;
            }
        }
    }

    private void SetAvailableUpdate(UpdateReleaseInfo? release, UpdateSettings? settings)
    {
        _availableUpdate = release;
        _availableUpdateSettings = settings;
        if (_mainViewModel is not null) _mainViewModel.AvailableUpdateVersion = release?.VersionDisplay;
        _trayIconManager?.SetAvailableUpdate(release?.VersionDisplay);
    }

    private void ShowAvailableUpdate(bool useCurrentPreferences = false, bool fromTray = false)
    {
        if (_isShuttingDown || _availableUpdate is not { } release || _availableUpdateSettings is not { } settings
            || _updateService is not { } service || _mainViewModel is not { } main)
            return;
        if (_updateWindow is null)
        {
            if (useCurrentPreferences && !main.TryGetUpdateSettings(out settings, out var error))
            {
                main.UpdateStatusText = error!;
                if (fromTray) _trayIconManager?.ShowBalloon("无法下载更新", error!, WinForms.ToolTipIcon.Warning);
                return;
            }
            if (useCurrentPreferences && release.IsPrerelease && !settings.IncludePrerelease)
            {
                SetAvailableUpdate(null, null);
                _ = CheckForUpdatesAsync(isManual: true, fromTray);
                return;
            }
            var viewModel = new UpdateDialogViewModel(release, service, settings, ApplyDownloadedUpdateAsync, async () =>
            {
                var result = await main.UpdatePreferenceAsync(config => config.Update.SkippedVersion = release.TagName);
                if (result.Success && _availableUpdate?.TagName == release.TagName)
                {
                    SetAvailableUpdate(null, null);
                    main.UpdateStatusText = $"已跳过 {release.VersionDisplay}。还可以手动检查更新。";
                }
                return result;
            }, _updateCleanup, _updateShutdown.Token);
            _updateWindow = new UpdateDialogWindow(viewModel);
            _updateWindow.Closed += (_, _) => _updateWindow = null;
        }
        _updateWindow.ShowAtCenter(_settingsWindow?.IsVisible == true ? _settingsWindow : _mainWindow);
    }

    private async Task<OperationResult> ApplyDownloadedUpdateAsync(string readyPackagePath, string sha256, AppDistributionKind kind)
    {
        if (_isShuttingDown)
            return OperationResult.Fail("程序正在退出。");

        var target = Environment.ProcessPath;
        var preconditions = UpdateInstaller.CheckInstallPreconditions(target, kind);
        if (!preconditions.Success)
            return preconditions;

        Process? installer = null;
        try
        {
            var start = UpdateInstaller.Prepare(_logs.Value.Store.Paths, target!, readyPackagePath, sha256, kind);
            installer = Process.Start(start) ?? throw new InvalidOperationException("Cannot start update helper.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_updateShutdown.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            if (await installer.StandardOutput.ReadLineAsync(timeout.Token) != "READY")
                throw new InvalidOperationException("Update helper did not initialize.");
        }
        catch (Exception ex)
        {
            try { installer?.StandardInput.Close(); }
            catch (IOException) { }
            installer?.Dispose();
            _logs.Value.Logger.Write(LogSeverity.Warning, "软件更新", "无法启动更新安装器。", ex.Message);
            return OperationResult.Fail("没能启动更新程序。可以再试一次，或点击「在浏览器打开」。");
        }

        using (installer)
        {
            try
            {
                _isShuttingDown = true;
                _updateShutdown.Cancel();
                StopAutoHideWatcher();
                if (_watchdog is not null) await _watchdog.StopAndWaitAsync(TimeSpan.FromSeconds(2));
                await StopComponentsAsync();
                ReleaseSingleInstance();
                await installer.StandardInput.WriteLineAsync("APPLY");
                await installer.StandardInput.FlushAsync();
            }
            catch (Exception ex)
            {
                _logs.Value.Logger.Write(LogSeverity.Error, "软件更新", "未能正常退出并提交更新。", ex.Message);
                WpfMessageBox.Show("这次没能完成更新。请重新打开软件后再试。", "软件更新",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                try { installer.StandardInput.Close(); }
                catch (IOException) { }
                CloseMainComponents();
                Shutdown(0);
            }
        }
        return OperationResult.Ok("正在重启并更新。");
    }

    private void OpenSettings(SettingsSection? targetSection = null)
    {
        if (_isShuttingDown || _mainViewModel is null) return;
        if (_settingsWindow is null)
        {
            var window = new SettingsWindow(_mainViewModel);
            window.Activated += OnAutoHideWindowChanged;
            window.Closed += (_, _) =>
            {
                _lastSettingsSection = window.CurrentSection;
                window.Activated -= OnAutoHideWindowChanged;
                if (ReferenceEquals(_settingsWindow, window))
                    _settingsWindow = null;
            };
            _settingsWindow = window;
            targetSection ??= _lastSettingsSection;
        }
        _settingsWindow.ShowAtCenter(_mainWindow, targetSection);
    }

    private void OpenOnboarding(bool resetToFirst)
    {
        if (_mainViewModel is null || _coordinator is null) return;
        if (_onboardingWindow is null)
        {
            var vm = new OnboardingViewModel(_coordinator.CurrentConfig.Clone(),
                () => _ = CompleteOnboardingAsync(), () => _ = CompleteOnboardingAsync());
            _onboardingWindow = new OnboardingWindow(vm);
            vm.CaptureNetworkRequested += CaptureNetworkForOnboarding;
            vm.ManualNetworkRequested += () => OpenSettings(SettingsSection.SpecialNetwork);
            vm.AddProcessRequested += PickProcessesForOnboarding;
            vm.WiredAdapterChanged += SetOnboardingWiredAdapter;
            vm.OpenDataDirectoryRequested += () => Process.Start(new ProcessStartInfo { FileName = _coordinator.DataDirectory, UseShellExecute = true });
            vm.AutoStartChanged += enabled => _ = ApplyOnboardingAutoStartAsync(enabled);
            vm.ThemeChanged += mode => { _mainViewModel.ChangeTheme(mode); RefreshOnboardingState(); };
            vm.MiniMascotChanged += enabled => _ = ApplyOnboardingMiniMascotAsync(enabled);
            _onboardingWindow.Closed += (_, _) => _onboardingWindow = null;
        }
        if (_onboardingWindow.DataContext is OnboardingViewModel model)
        {
            model.Refresh(_coordinator.CurrentConfig.Clone(), _coordinator.GetPhysicalWiredAdapters());
            if (resetToFirst) model.Step = 1;
        }
        _onboardingWindow.ShowAtCenter(_mainWindow);
    }

    private async Task ApplyOnboardingAutoStartAsync(bool enabled)
    {
        await HandleAutoStartToggleAsync(enabled);
        RefreshOnboardingState();
    }

    private async Task ApplyOnboardingMiniMascotAsync(bool enabled)
    {
        await UpdatePreferenceAsync(cfg => cfg.FloatingWindow.MiniMascotMode = enabled);
        RefreshOnboardingState();
    }

    private void RefreshOnboardingState()
    {
        if (_onboardingWindow is not null && _coordinator is not null)
            _onboardingWindow.RefreshConfig(_coordinator.CurrentConfig.Clone(), _coordinator.GetPhysicalWiredAdapters());
    }

    private async Task CompleteOnboardingAsync()
    {
        if (_completingOnboarding || _onboardingWindow is null) return;
        _completingOnboarding = true;
        try
        {
            if (_mainViewModel is not null && !_isShuttingDown)
            {
                var result = await _mainViewModel.UpdatePreferenceAsync(cfg => cfg.HasCompletedOnboarding = true);
                if (!result.Success)
                    _trayIconManager?.ShowBalloon("设置未保存", result.Message, WinForms.ToolTipIcon.Warning);
            }
            _onboardingWindow?.CloseAfterCompletion();
        }
        finally
        {
            _completingOnboarding = false;
        }
    }

    private async void CaptureNetworkForOnboarding()
    {
        if (_coordinator is null || _onboardingWindow is null || _mainViewModel is null) return;
        var dialog = new NetworkCaptureDialog(_coordinator.CaptureCurrentPhysicalNetworks()) { Owner = _onboardingWindow };
        if (dialog.ShowDialog() != true) return;
        var result = await _mainViewModel.UpdatePreferenceAsync(cfg =>
        {
            var rule = cfg.SpecialNetwork.Rules.FirstOrDefault(r => r.Enabled);
            if (rule is null) { rule = new SpecialNetworkRule { Enabled = true, Name = "校园网" }; cfg.SpecialNetwork.Rules.Add(rule); }
            rule.Ssids = rule.Ssids.Concat(dialog.SelectedSsids).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            rule.CidrSubnets = rule.CidrSubnets.Concat(dialog.SelectedCidrs).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            rule.DefaultGateways = rule.DefaultGateways.Concat(dialog.SelectedGateways).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            rule.DnsSuffixes = rule.DnsSuffixes.Concat(dialog.SelectedDnsSuffixes).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        });
        if (result.Success) { _mainViewModel.RefreshAfterOnboardingSave(); RefreshOnboardingState(); }
    }

    private async void PickProcessesForOnboarding()
    {
        if (_coordinator is null || _onboardingWindow is null || _mainViewModel is null) return;
        var dialog = new ProcessPickerDialog(_coordinator.GetRunningProcessCandidates()) { Owner = _onboardingWindow };
        if (dialog.ShowDialog() != true) return;
        var result = await _mainViewModel.UpdatePreferenceAsync(cfg =>
        {
            foreach (var item in dialog.SelectedCandidates)
                if (!cfg.VpnDetection.ProcessRules.Any(r => string.Equals(r.Pattern.Trim(), item.ProcessName.Trim(), StringComparison.OrdinalIgnoreCase)))
                    cfg.VpnDetection.ProcessRules.Add(new VpnProcessRule { Pattern = item.ProcessName.Trim(), DisplayName = item.ProcessName.Trim(), Enabled = true });
        });
        if (result.Success) { _mainViewModel.RefreshAfterOnboardingSave(); RefreshOnboardingState(); }
    }

    private async void SetOnboardingWiredAdapter(WiredAdapterCandidate candidate, bool managed)
    {
        if (_coordinator is null || _mainViewModel is null || _onboardingWindow is null) return;
        var result = await _mainViewModel.UpdatePreferenceAsync(config =>
        {
            config.PreemptiveLock.ManagedWiredAdapters.RemoveAll(a => string.Equals(a.Id, candidate.Id, StringComparison.OrdinalIgnoreCase));
            if (managed) config.PreemptiveLock.ManagedWiredAdapters.Add(new ManagedWiredAdapterConfig { Id = candidate.Id, Name = candidate.Name, Description = candidate.Description });
        });
        if (result.Success) { _mainViewModel.RefreshAfterOnboardingSave(); RefreshOnboardingState(); }
    }

    private void OnCoordinatorStateChanged(object? sender, GuardStateSnapshot snapshot)
    {
        if (_isShuttingDown)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_isShuttingDown || _coordinator is null || _floatingWindow is null || _trayIconManager is null || _mainViewModel is null)
            {
                return;
            }

            var config = _coordinator.CurrentConfig;
            RefreshOnboardingState();
            _floatingWindow.ApplyConfigAndSnapshot(snapshot, config);
            _mainViewModel.ApplySnapshot(snapshot);
            _trayIconManager.UpdateState(snapshot, config, _floatingWindow.IsVisible);
        });
    }

    private void OnCoordinatorLogAdded(object? sender, GuardLogEntry entry)
    {
        if (_isShuttingDown)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!_isShuttingDown)
            {
                _mainViewModel?.AppendLog(entry);
            }
        });
    }

    private void SetMiniMascotMode(bool enabled) =>
        _ = UpdatePreferenceAsync(cfg => cfg.FloatingWindow.MiniMascotMode = enabled);

    private void SetMascotBubbleEnabled(bool enabled) =>
        _ = UpdatePreferenceAsync(cfg => cfg.FloatingWindow.MascotBubbleEnabled = enabled);

    private async Task UpdatePreferenceAsync(Action<AppConfig> mutator, bool syncConflict = false)
    {
        if (_mainViewModel is null || _isShuttingDown) return;
        var result = await _mainViewModel.UpdatePreferenceAsync(mutator, syncConflict);
        if (!result.Success)
            _trayIconManager?.ShowBalloon("设置未保存", result.Message, WinForms.ToolTipIcon.Warning);
    }

    private async Task HandleManualCloseVpnAsync()
    {
        if (_coordinator is null)
        {
            return;
        }

        var result = await _coordinator.ExecuteManualCloseVpnAsync();
        _trayIconManager?.ShowBalloon(
            "VPN 手动处置结果",
            result.Message,
            result.Success ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Warning);
    }

    private async Task HandleEmergencyClearProxyAsync()
    {
        if (_coordinator is null)
        {
            return;
        }

        var result = await _coordinator.EmergencyClearSystemProxyAsync();
        _trayIconManager?.ShowBalloon(
            "系统代理急救清理",
            result.Message,
            result.Success ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Error);
    }

    private async Task HandleEmergencyUnlockNetworkAsync()
    {
        if (_coordinator is null) return;
        var result = await _coordinator.UnlockAllNetworkLocksAsync();
        _trayIconManager?.ShowBalloon("网络锁定急救", result.Message,
            result.Success ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Warning);
    }

    private async Task HandleResolveWiredLinkDownAsync(bool closeVpn)
    {
        if (_coordinator is null) return;
        var result = await _coordinator.ResolveWiredLinkDownAsync(closeVpn);
        _trayIconManager?.ShowBalloon("有线网口处置", result.Message,
            result.Success ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Warning);
    }

    private async Task HandleAutoStartToggleAsync(bool enabled)
    {
        if (_mainViewModel is null)
        {
            return;
        }

        var result = await _mainViewModel.SetAutoStartAsync(enabled);
        _trayIconManager?.ShowBalloon(
            "开机自动启动设置",
            result.Message,
            result.Success ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Warning);
    }

    private async Task ShutdownGracefullyAsync()
    {
        _watchdog?.SignalGracefulExit();
        if (_isShuttingDown)
        {
            return;
        }
        _isShuttingDown = true;
        _updateShutdown.Cancel();
        StopAutoHideWatcher();

        try
        {
            await StopComponentsAsync();
        }
        catch
        {
            // 退出阶段容错，确保进程彻底结束
        }

        CloseMainComponents();
        Shutdown(0);
    }

    private async Task StopComponentsAsync()
    {
        if (_mainViewModel is not null) await _mainViewModel.FinishWritesAsync();
        _updateWindow?.ForceClose();
        _settingsWindow?.ForceClose();
        _settingsWindow = null;
        _onboardingWindow?.ForceClose();
        _onboardingWindow = null;
        if (_updateService is { } updateService)
            await updateService.WaitForDownloadsAsync(TimeSpan.FromSeconds(2));
        if (_coordinator is not { } coordinator) return;
        coordinator.StateChanged -= OnCoordinatorStateChanged;
        coordinator.LogAdded -= OnCoordinatorLogAdded;
        await coordinator.StopAsync();
        coordinator.Dispose();
        _coordinator = null;
    }

    private void CloseMainComponents()
    {
        _trayIconManager?.Dispose();
        _trayIconManager = null;

        _floatingViewModel?.Dispose();
        _floatingViewModel = null;

        _floatingWindow?.ForceCloseWindow();
        _mainWindow?.ForceCloseWindow();
    }

    private void ReleaseSingleInstance()
    {
        if (_singleInstanceMutex is not { } mutex || !_ownsSingleInstance) return;
        mutex.ReleaseMutex();
        _ownsSingleInstance = false;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _watchdog?.SignalGracefulExit();
        _watchdogSessionEnding?.Cancel();
        _isShuttingDown = true;
        _updateShutdown.Cancel();
        _updateService?.Dispose();
        StopAutoHideWatcher();
        try { _coordinator?.Dispose(); }
        catch (Exception ex) { _crashLogger.Write("Shutdown", ex, terminating: false); }
        _watchdog?.Dispose();
        _trayIconManager?.Dispose();
        _floatingViewModel?.Dispose();
        if (_singleInstanceMutex is { } mutex)
        {
            ReleaseSingleInstance();
            mutex.Dispose();
            _singleInstanceMutex = null;
        }
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        base.OnExit(e);
    }
}
