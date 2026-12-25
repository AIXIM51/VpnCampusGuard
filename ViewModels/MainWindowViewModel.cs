using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Services;
using VpnCampusGuard.Themes;

namespace VpnCampusGuard.ViewModels;

public enum SettingsSection
{
    CampusProtection, // 页面 1：校园网与防护
    VpnApps,          // 页面 2：我的 VPN 软件
    MascotAutoHide,   // 页面 3：桌宠与免打扰
    GeneralUpdate,    // 页面 4：常规与更新
    Logs              // 页面 5：运行日志
}

/// <summary>总览与设置视图共享的实时状态、配置编辑模型与全局自动保存引擎。</summary>
public sealed class MainWindowViewModel : ObservableObject
{
    private readonly IGuardCoordinator _coordinator;
    private readonly Action _resetFloatingPositionAction;
    private readonly Action<bool> _setFloatingVisibleAction;
    private readonly Action<bool> _setFloatingLockedAction;
    private readonly Action<bool> _setFloatingMiniMascotModeAction;
    private readonly Action<bool> _setMascotBubbleEnabledAction;
    private readonly Action<double> _previewFloatingOpacityAction;
    private readonly SynchronizationContext? _uiContext;
    private readonly TimeSpan _autoSaveDebounce;
    private readonly TimeSpan _savedHintDuration;

    private AppConfig _workingConfig;
    private bool _isSettingsViewOpen;
    private SettingsSection _selectedSettingsSection = SettingsSection.CampusProtection;
    private bool _restoringDraft;
    private int _suppressAutoSaveDepth;
    private bool _updatingPrimaryCampusSsids;

    // 自动保存串行引擎状态
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly object _autoSaveGate = new();
    private long _draftRevision;
    private long _savedRevision;
    private int _activeWriteCount;
    private bool _hasDebouncePending;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _hintCts;
    private double? _pendingFloatingOpacity;
    private double? _pendingMascotScale;
    private OperationResult _lastWriteResult = OperationResult.Ok("配置已是最新。");
    private int _themeRevision;
    private bool _closing;

    private string _autoSaveHintText = string.Empty;
    private bool _isAutoSaveHintVisible;
    private bool _isAutoSaveError;
    private string _updateMirrorValidationHint = string.Empty;

    private string _overallStatusBadge = "守护正常";
    private string _specialNetworkSummary = "正在检测...";
    private string _vpnSummary = "正在检测...";
    private string _systemProxySummary = "未启用";
    private string _locationWarningText = string.Empty;
    private bool _hasLocationWarning;
    private string _pauseBannerText = string.Empty;
    private bool _isPaused;
    private string _dataDirectoryText = string.Empty;
    private string _logsDirectoryText = string.Empty;
    private string _statusMessage = "就绪";

    private SpecialNetworkRuleEditor? _selectedSpecialRule;
    private string _newProcessPattern = string.Empty;
    private string _newProcessDisplayName = string.Empty;
    private bool _newProcessForceTrigger;
    private string _newAutoHidePattern = string.Empty;
    private string _newAutoHideDisplayName = string.Empty;
    private AutoHideAppMatchMode _newAutoHideMatchMode;
    private string _excludedFullscreenProcessesText;
    private bool _isAutoHiddenByApp;
    private string _autoHideSummary = string.Empty;
    private string _logFilterSeverity = "全部";

    public MainWindowViewModel(
        IGuardCoordinator coordinator,
        Action resetFloatingPositionAction,
        Action<bool> setFloatingVisibleAction,
        Action<bool> setFloatingLockedAction,
        Action<bool> setFloatingMiniMascotModeAction,
        Action<bool> setMascotBubbleEnabledAction,
        Action<double> previewFloatingOpacityAction)
        : this(
            coordinator,
            resetFloatingPositionAction,
            setFloatingVisibleAction,
            setFloatingLockedAction,
            setFloatingMiniMascotModeAction,
            setMascotBubbleEnabledAction,
            previewFloatingOpacityAction,
            autoSaveDebounce: null,
            savedHintDuration: null)
    {
    }

    internal MainWindowViewModel(
        IGuardCoordinator coordinator,
        Action resetFloatingPositionAction,
        Action<bool> setFloatingVisibleAction,
        Action<bool> setFloatingLockedAction,
        Action<bool> setFloatingMiniMascotModeAction,
        Action<bool> setMascotBubbleEnabledAction,
        Action<double> previewFloatingOpacityAction,
        TimeSpan? autoSaveDebounce = null,
        TimeSpan? savedHintDuration = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _resetFloatingPositionAction = resetFloatingPositionAction;
        _setFloatingVisibleAction = setFloatingVisibleAction;
        _setFloatingLockedAction = setFloatingLockedAction;
        _setFloatingMiniMascotModeAction = setFloatingMiniMascotModeAction;
        _setMascotBubbleEnabledAction = setMascotBubbleEnabledAction;
        _previewFloatingOpacityAction = previewFloatingOpacityAction;
        _uiContext = SynchronizationContext.Current;
        _autoSaveDebounce = autoSaveDebounce.HasValue
            ? (autoSaveDebounce.Value < TimeSpan.Zero ? TimeSpan.Zero : autoSaveDebounce.Value)
            : SettingsAutoSavePolicy.DefaultDebounce;
        _savedHintDuration = savedHintDuration.HasValue
            ? (savedHintDuration.Value < TimeSpan.Zero ? TimeSpan.Zero : savedHintDuration.Value)
            : SettingsAutoSavePolicy.DefaultSavedHintDuration;

        _workingConfig = coordinator.CurrentConfig.Clone();
        _excludedFullscreenProcessesText = string.Join(", ", _workingConfig.AutoHide.ExcludedFullscreenProcesses);

        ToggleThemeCommand = new RelayCommand(() => ChangeTheme(IsDarkTheme ? AppThemeMode.Light : AppThemeMode.Dark));
        OpenOnboardingCommand = new RelayCommand(() => OpenOnboardingRequested?.Invoke());
        OpenSettingsCommand = new RelayCommand(target => OpenSettings(target as SettingsSection?));
        OpenLogsSettingsCommand = new RelayCommand(() => OpenSettings(SettingsSection.Logs));
        BackToOverviewCommand = new RelayCommand(() =>
        {
            _ = FlushAutoSaveAsync();
            BackToOverviewRequested?.Invoke();
        });
        ForceScanCommand = new AsyncRelayCommand(ForceScanAsync);
        EmergencyClearProxyCommand = new AsyncRelayCommand(EmergencyClearProxyAsync);
        ManualCloseVpnCommand = new AsyncRelayCommand(ManualCloseVpnAsync);
        UnlockAllNetworkLocksCommand = new AsyncRelayCommand(async () =>
        {
            var result = await UnlockAllNetworkLocksAsync();
            StatusMessage = result.Message;
        });
        ToggleManualWiredIsolationCommand = new AsyncRelayCommand(async () =>
        {
            var result = await _coordinator.SetManualWiredIsolationAsync(!PreemptiveLock.IsWiredIsolated);
            StatusMessage = result.Message;
        });
        ResumeMonitoringCommand = new RelayCommand(() =>
        {
            _coordinator.ResumeMonitoring();
            StatusMessage = "已恢复实时互斥监控";
        });

        AddSpecialRuleCommand = new RelayCommand(AddSpecialRule);
        DeleteSpecialRuleCommand = new RelayCommand(DeleteSelectedSpecialRule, () => SelectedSpecialRule is not null);
        SaveAllConfigCommand = new AsyncRelayCommand(FlushAutoSaveAsync);
        CheckForUpdatesCommand = new AsyncRelayCommand(
            () => CheckForUpdatesRequested?.Invoke() ?? Task.CompletedTask, () => !IsCheckingForUpdates);
        ShowUpdateCommand = new RelayCommand(() => ShowUpdateRequested?.Invoke());
        AddManualProcessRuleCommand = new RelayCommand(AddManualProcessRule);
        RemoveProcessRuleCommand = new RelayCommand(obj =>
        {
            if (obj is VpnProcessRuleEditor editor)
            {
                ProcessRules.Remove(editor);
            }
        });
        RestoreDefaultProcessRulesCommand = new RelayCommand(RestoreDefaultProcessRules);
        AddAutoHideRuleCommand = new RelayCommand(AddManualAutoHideRule);
        RemoveAutoHideRuleCommand = new RelayCommand(obj =>
        {
            if (obj is AutoHideAppRuleEditor editor)
                AutoHideRules.Remove(editor);
        });

        RefreshAdaptersCommand = new RelayCommand(RefreshAdapterInventory);
        SetAdapterOverrideCommand = new RelayCommand(SetAdapterOverride);

        ResetFloatingPositionCommand = new RelayCommand(() =>
        {
            _resetFloatingPositionAction();
            StatusMessage = "悬浮窗已重置到右下角默认位置";
        });
        ToggleAutoStartCommand = new AsyncRelayCommand(ToggleAutoStartAsync);

        ClearLogsCommand = new RelayCommand(() =>
        {
            _coordinator.ClearLogs();
            ReloadLogs();
            StatusMessage = "已清空内存日志列表";
        });
        OpenDataDirectoryCommand = new RelayCommand(OpenDataDirectory);
        OpenLogsDirectoryCommand = new RelayCommand(OpenLogsDirectory);

        _restoringDraft = true;
        try
        {
            UpdateDefenseSummary(_workingConfig);
            ReloadRuleEditors();
            RefreshKnownVpnPrograms(PreemptiveLock);
            foreach (var rule in _workingConfig.AutoHide.CustomBlockRules)
                AutoHideRules.Add(AutoHideAppRuleEditor.FromModel(rule));
            TrackSpecialRuleEditors();
            TrackRuleEditors(ProcessRules, SettingsAutoSavePolicy.GetProcessRulePropertyMode);
            TrackRuleEditors(AutoHideRules, SettingsAutoSavePolicy.GetAutoHideRulePropertyMode);
            RefreshAdapterInventory();
            ReloadLogs();
            ValidateUpdateMirrorDraft(updateHintBanner: false);
        }
        finally
        {
            _restoringDraft = false;
        }
    }

    public string AppVersionDisplay => AppVersionInfo.DisplayVersion;

    // === 自动保存状态与轻量提示 ===
    public bool HasPendingAutoSave
    {
        get
        {
            lock (_autoSaveGate)
            {
                return _draftRevision != _savedRevision || _hasDebouncePending || _activeWriteCount > 0;
            }
        }
    }

    /// <summary>兼容旧调用方，等价于 HasPendingAutoSave。</summary>
    public bool HasPendingChanges => HasPendingAutoSave;

    public string AutoSaveHintText
    {
        get => _autoSaveHintText;
        private set => SetProperty(ref _autoSaveHintText, value);
    }

    public bool IsAutoSaveHintVisible
    {
        get => _isAutoSaveHintVisible;
        private set => SetProperty(ref _isAutoSaveHintVisible, value);
    }

    public bool IsAutoSaveError
    {
        get => _isAutoSaveError;
        private set => SetProperty(ref _isAutoSaveError, value);
    }

    public string UpdateMirrorValidationHint
    {
        get => _updateMirrorValidationHint;
        private set
        {
            if (SetProperty(ref _updateMirrorValidationHint, value))
            {
                OnPropertyChanged(nameof(HasUpdateMirrorValidationHint));
            }
        }
    }

    public bool HasUpdateMirrorValidationHint => !string.IsNullOrWhiteSpace(UpdateMirrorValidationHint);

    public AsyncRelayCommand CheckForUpdatesCommand { get; }
    public RelayCommand ShowUpdateCommand { get; }
    internal event Func<Task>? CheckForUpdatesRequested;
    internal event Action? ShowUpdateRequested;

    private bool _isCheckingForUpdates;
    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        internal set
        {
            if (!SetProperty(ref _isCheckingForUpdates, value)) return;
            OnPropertyChanged(nameof(CheckForUpdatesButtonText));
            CheckForUpdatesCommand.RaiseCanExecuteChanged();
        }
    }
    public string CheckForUpdatesButtonText => IsCheckingForUpdates ? "正在检查…" : "立即检查更新";

    private string _updateStatusText = "还没有检查过更新。";
    public string UpdateStatusText { get => _updateStatusText; internal set => SetProperty(ref _updateStatusText, value); }

    private string? _availableUpdateVersion;
    public string? AvailableUpdateVersion
    {
        get => _availableUpdateVersion;
        internal set
        {
            if (!SetProperty(ref _availableUpdateVersion, value)) return;
            OnPropertyChanged(nameof(HasAvailableUpdate));
            OnPropertyChanged(nameof(ShowUpdateButtonText));
        }
    }
    public bool HasAvailableUpdate => AvailableUpdateVersion is not null;
    public string ShowUpdateButtonText => $"查看新版本 {AvailableUpdateVersion}";

    public bool UpdateAutoCheckOnStartup
    {
        get => _workingConfig.Update.AutoCheckOnStartup;
        set => SetUpdateDraft(UpdateAutoCheckOnStartup, value, v => _workingConfig.Update.AutoCheckOnStartup = v, debounced: false);
    }
    public bool UpdateIncludePrerelease
    {
        get => _workingConfig.Update.IncludePrerelease;
        set => SetUpdateDraft(UpdateIncludePrerelease, value, v => _workingConfig.Update.IncludePrerelease = v, debounced: false);
    }
    public UpdateDownloadRouteMode UpdateDownloadRouteMode
    {
        get => _workingConfig.Update.DownloadRouteMode;
        set => SetUpdateDraft(UpdateDownloadRouteMode, value, v => _workingConfig.Update.DownloadRouteMode = v, debounced: false);
    }
    public string UpdateCustomMirrorPrefix
    {
        get => _workingConfig.Update.CustomMirrorPrefix;
        set
        {
            var incoming = value ?? string.Empty;
            if (string.Equals(_workingConfig.Update.CustomMirrorPrefix, incoming, StringComparison.Ordinal))
                return;
            _workingConfig.Update.CustomMirrorPrefix = incoming;
            OnPropertyChanged();
            ValidateUpdateMirrorDraft(updateHintBanner: true);
            ScheduleAutoSave(debounced: true);
        }
    }
    public IReadOnlyList<AutoHideOption<UpdateDownloadRouteMode>> UpdateDownloadRouteOptions { get; } =
    [
        new(Contracts.UpdateDownloadRouteMode.AutoMirrorFallback, "自动选最快（内置国内加速，推荐）"),
        new(Contracts.UpdateDownloadRouteMode.DomesticMirrorFirst, "优先使用内置国内镜像"),
        new(Contracts.UpdateDownloadRouteMode.OfficialOnly, "仅直连 GitHub 官方")
    ];

    private void SetUpdateDraft<T>(T current, T value, Action<T> assign, bool debounced,
        [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        assign(value);
        OnPropertyChanged(property);
        ScheduleAutoSave(debounced);
    }

    private bool ValidateUpdateMirrorDraft(bool updateHintBanner)
    {
        var valid = GitHubMirrorCatalog.TryNormalizeCustomMirrorPrefix(
            _workingConfig.Update.CustomMirrorPrefix, out _, out var error);
        var hint = valid ? string.Empty : (error ?? "请填写 https:// 开头的加速地址。");
        UpdateMirrorValidationHint = hint;

        if (updateHintBanner)
        {
            if (!valid)
            {
                ShowValidationErrorHint(hint);
            }
            else if (IsAutoSaveError)
            {
                IsAutoSaveError = false;
            }
        }
        return valid;
    }

    internal bool TryGetUpdateSettings(out UpdateSettings settings, out string? error)
    {
        var valid = GitHubMirrorCatalog.TryNormalizeCustomMirrorPrefix(UpdateCustomMirrorPrefix, out var prefix, out error);
        settings = new UpdateSettings
        {
            AutoCheckOnStartup = UpdateAutoCheckOnStartup,
            IncludePrerelease = UpdateIncludePrerelease,
            DownloadRouteMode = UpdateDownloadRouteMode,
            CustomMirrorPrefix = prefix
        };
        return valid;
    }

    public AsyncRelayCommand UnlockAllNetworkLocksCommand { get; }
    public AsyncRelayCommand ToggleManualWiredIsolationCommand { get; }
    public bool PreemptiveLockEnabled
    {
        get => _workingConfig.PreemptiveLock.Enabled;
        set
        {
            if (_workingConfig.PreemptiveLock.Enabled == value) return;
            _workingConfig.PreemptiveLock.Enabled = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }
    public bool LockWifiEnabled
    {
        get => _workingConfig.PreemptiveLock.LockWifiEnabled;
        set
        {
            if (_workingConfig.PreemptiveLock.LockWifiEnabled == value) return;
            _workingConfig.PreemptiveLock.LockWifiEnabled = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }
    public bool LockWiredEnabled
    {
        get => _workingConfig.PreemptiveLock.LockWiredEnabled;
        set
        {
            if (_workingConfig.PreemptiveLock.LockWiredEnabled == value) return;
            _workingConfig.PreemptiveLock.LockWiredEnabled = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }
    public bool LockOnVpnStandby
    {
        get => _workingConfig.PreemptiveLock.LockOnVpnStandby;
        set
        {
            if (_workingConfig.PreemptiveLock.LockOnVpnStandby == value) return;
            _workingConfig.PreemptiveLock.LockOnVpnStandby = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }

    public bool LockVpnOutboundOnCampus
    {
        get => _workingConfig.PreemptiveLock.LockVpnOutboundOnCampus;
        set
        {
            if (_workingConfig.PreemptiveLock.LockVpnOutboundOnCampus == value) return;
            _workingConfig.PreemptiveLock.LockVpnOutboundOnCampus = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }

    private readonly HashSet<string> _removedVpnPaths = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<KnownVpnProgramRow> KnownVpnPrograms { get; private set; } = [];
    public bool HasNoKnownVpnPrograms => KnownVpnPrograms.Count == 0;

    public IReadOnlyList<RunningProcessCandidate> GetVpnFirewallCandidates() =>
        _coordinator.GetRunningProcessCandidates(distinguishExecutablePaths: true).Select(candidate =>
        {
            var pathKnown = VpnExecutablePathPolicy.TryNormalize(candidate.ExecutablePath) is { } path
                && _workingConfig.PreemptiveLock.KnownVpnExecutablePaths.Contains(path, StringComparer.OrdinalIgnoreCase);
            var processCovered = VpnRuleMergePolicy.IsCoveredByEnabledProcessRules(candidate.ProcessName, ProcessRules);
            return new RunningProcessCandidate
            {
                ProcessName = candidate.ProcessName,
                InstanceCount = candidate.InstanceCount,
                SampleWindowTitle = candidate.SampleWindowTitle,
                ExecutablePath = candidate.ExecutablePath,
                AlreadyMonitored = pathKnown || processCovered
            };
        }).ToArray();

    /// <summary>页面 2 统一添加：从运行中进程列表一处添加，同时写入校园网禁联网路径与进程检测规则并立即自动保存。</summary>
    public void AddUnifiedVpnPrograms(IEnumerable<RunningProcessCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        VpnRuleMergePolicy.MergeSummary summary;
        _suppressAutoSaveDepth++;
        try
        {
            summary = VpnRuleMergePolicy.MergeIntoEditors(
                _workingConfig.PreemptiveLock.KnownVpnExecutablePaths,
                _removedVpnPaths,
                ProcessRules,
                candidates);
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }

        if (summary.AddedPaths > 0)
            RefreshKnownVpnPrograms(PreemptiveLock);

        StatusMessage = VpnRuleMergePolicy.FormatStatusMessage(summary);

        if (summary.HasChanges)
            ScheduleAutoSave(debounced: false);
    }

    /// <summary>页面 2 统一添加：从手动选择的 .exe 路径一处添加，同时写入校园网禁联网路径与进程检测规则并立即自动保存。</summary>
    public void AddUnifiedVpnExecutables(IEnumerable<string?> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        VpnRuleMergePolicy.MergeSummary summary;
        _suppressAutoSaveDepth++;
        try
        {
            summary = VpnRuleMergePolicy.MergeExecutablesIntoEditors(
                _workingConfig.PreemptiveLock.KnownVpnExecutablePaths,
                _removedVpnPaths,
                ProcessRules,
                paths);
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }

        if (summary.AddedPaths > 0)
            RefreshKnownVpnPrograms(PreemptiveLock);

        StatusMessage = VpnRuleMergePolicy.FormatStatusMessage(summary);

        if (summary.HasChanges)
            ScheduleAutoSave(debounced: false);
    }

    public void AddKnownVpnPrograms(IEnumerable<string?> paths)
    {
        int added = 0, unavailable = 0, rejected = 0;
        var list = _workingConfig.PreemptiveLock.KnownVpnExecutablePaths;
        foreach (var value in paths)
        {
            if (string.IsNullOrWhiteSpace(value)) { unavailable++; continue; }
            if (VpnExecutablePathPolicy.TryNormalize(value) is not { } path) { rejected++; continue; }
            if (list.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            _removedVpnPaths.Remove(path);
            list.Add(path);
            added++;
        }
        if (added > 0)
        {
            RefreshKnownVpnPrograms(PreemptiveLock);
            ScheduleAutoSave(debounced: false);
        }
        var messages = new List<string>();
        if (added > 0) messages.Add($"已添加 {added} 个程序并自动保存。");
        if (unavailable > 0) messages.Add($"有 {unavailable} 个程序暂时读不到文件位置，可以手动选择 .exe 文件。");
        if (rejected > 0) messages.Add($"已跳过 {rejected} 个系统程序、受保护程序或无效路径。");
        StatusMessage = messages.Count > 0 ? string.Join(" ", messages) : "所选程序已在名单中。";
    }

    public void RemoveKnownVpnProgram(string path)
    {
        if (_workingConfig.PreemptiveLock.KnownVpnExecutablePaths.RemoveAll(p =>
            string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) == 0) return;
        _removedVpnPaths.Add(path);
        RefreshKnownVpnPrograms(PreemptiveLock);
        ScheduleAutoSave(debounced: false);
    }

    private void RefreshKnownVpnPrograms(PreemptiveLockStatus status, IEnumerable<string>? learnedPaths = null)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var paths = _workingConfig.PreemptiveLock.KnownVpnExecutablePaths;
        if (learnedPaths is not null)
            paths.AddRange(learnedPaths.Except(_removedVpnPaths, comparer).Except(paths, comparer).ToArray());
        var rules = status.LockedFirewallRules.ToDictionary(rule => rule.ExecutablePath, comparer);
        var rows = paths.Select(path => new KnownVpnProgramRow(Path.GetFileName(path), path,
            rules.TryGetValue(path, out var rule) ? rule.Applied ? "已封锁" : "待确认" : "—")).ToArray();
        if (KnownVpnPrograms.SequenceEqual(rows)) return;
        KnownVpnPrograms = rows;
        OnPropertyChanged(nameof(KnownVpnPrograms));
        OnPropertyChanged(nameof(HasNoKnownVpnPrograms));
    }

    private void TrackSpecialRuleEditors()
    {
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SpecialNetworkRuleEditor.SsidsText)
                && !_updatingPrimaryCampusSsids
                && ReferenceEquals(sender, GetPrimarySpecialRule()))
            {
                OnPropertyChanged(nameof(PrimaryCampusSsidsText));
            }

            if (e.PropertyName is nameof(SpecialNetworkRuleEditor.Enabled)
                or nameof(SpecialNetworkRuleEditor.SsidsText)
                or nameof(SpecialNetworkRuleEditor.CidrSubnetsText)
                or nameof(SpecialNetworkRuleEditor.DefaultGatewaysText)
                or nameof(SpecialNetworkRuleEditor.DnsSuffixesText)
                or nameof(SpecialNetworkRuleEditor.IntranetProbeTarget))
            {
                OnPropertyChanged(nameof(PrimaryCampusSummaryText));
            }

            var mode = SettingsAutoSavePolicy.GetSpecialRulePropertyMode(e.PropertyName);
            if (mode != AutoSaveTriggerMode.None)
                ScheduleAutoSave(mode == AutoSaveTriggerMode.Debounced);
        }

        foreach (var item in SpecialNetworkRules) item.PropertyChanged += Changed;
        SpecialNetworkRules.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null)
                foreach (SpecialNetworkRuleEditor item in e.OldItems) item.PropertyChanged -= Changed;
            if (e.NewItems is not null)
                foreach (SpecialNetworkRuleEditor item in e.NewItems) item.PropertyChanged += Changed;

            OnPropertyChanged(nameof(HasMultipleSpecialRules));
            if (!_updatingPrimaryCampusSsids)
                OnPropertyChanged(nameof(PrimaryCampusSsidsText));
            OnPropertyChanged(nameof(PrimaryCampusSummaryText));
            ScheduleAutoSave(debounced: false);
        };
    }

    private void TrackRuleEditors<T>(ObservableCollection<T> editors, Func<string?, AutoSaveTriggerMode> modeSelector)
        where T : ObservableObject
    {
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            var mode = modeSelector(e.PropertyName);
            if (mode != AutoSaveTriggerMode.None)
                ScheduleAutoSave(mode == AutoSaveTriggerMode.Debounced);
        }

        foreach (var item in editors) item.PropertyChanged += Changed;
        editors.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null)
                foreach (T item in e.OldItems) item.PropertyChanged -= Changed;
            if (e.NewItems is not null)
                foreach (T item in e.NewItems) item.PropertyChanged += Changed;
            ScheduleAutoSave(debounced: false);
        };
    }

    // === 总览页集合 ===
    public ObservableCollection<PhysicalNetworkAdapterInfo> ActivePhysicalAdapters { get; } = new();
    public ObservableCollection<VirtualAdapterStatus> ActiveVpnAdapters { get; } = new();
    public ObservableCollection<DetectedProcessInfo> MatchedVpnProcesses { get; } = new();

    // === 规则编辑集合 ===
    public ObservableCollection<SpecialNetworkRuleEditor> SpecialNetworkRules { get; } = new();
    public ObservableCollection<VpnProcessRuleEditor> ProcessRules { get; } = new();
    public ObservableCollection<NetworkAdapterInventoryRow> AllNetworkAdapters { get; } = new();

    // === 日志集合（最新在顶部）===
    public ObservableCollection<GuardLogEntry> VisibleLogs { get; } = new();
    private readonly List<GuardLogEntry> _allCachedLogs = new();

    // === 视图导航 ===
    public bool IsSettingsViewOpen
    {
        get => _isSettingsViewOpen;
        private set => SetProperty(ref _isSettingsViewOpen, value);
    }

    public SettingsSection SelectedSettingsSection
    {
        get => _selectedSettingsSection;
        set
        {
            if (SetProperty(ref _selectedSettingsSection, value))
            {
                _ = FlushAutoSaveAsync();
            }
        }
    }

    public void OpenSettings(SettingsSection? section = null)
    {
        if (section.HasValue) SelectedSettingsSection = section.Value;
        IsSettingsViewOpen = true;
    }

    public void OpenOverview()
    {
        _ = FlushAutoSaveAsync();
        IsSettingsViewOpen = false;
    }

    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenLogsSettingsCommand { get; }
    public RelayCommand BackToOverviewCommand { get; }
    public event Action? BackToOverviewRequested;

    // === 命令 ===
    public AsyncRelayCommand ForceScanCommand { get; }
    public AsyncRelayCommand EmergencyClearProxyCommand { get; }
    public AsyncRelayCommand ManualCloseVpnCommand { get; }
    public RelayCommand ResumeMonitoringCommand { get; }

    public RelayCommand AddSpecialRuleCommand { get; }
    public RelayCommand DeleteSpecialRuleCommand { get; }
    public AsyncRelayCommand SaveAllConfigCommand { get; }

    public RelayCommand AddManualProcessRuleCommand { get; }
    public RelayCommand RemoveProcessRuleCommand { get; }
    public RelayCommand RestoreDefaultProcessRulesCommand { get; }
    public RelayCommand RefreshAdaptersCommand { get; }
    public RelayCommand SetAdapterOverrideCommand { get; }

    public RelayCommand ResetFloatingPositionCommand { get; }
    public AsyncRelayCommand ToggleAutoStartCommand { get; }
    public RelayCommand ClearLogsCommand { get; }
    public RelayCommand OpenDataDirectoryCommand { get; }
    public RelayCommand OpenLogsDirectoryCommand { get; }

    // === 总览状态属性 ===
    public string OverallStatusBadge
    {
        get => _overallStatusBadge;
        private set => SetProperty(ref _overallStatusBadge, value);
    }

    public string SpecialNetworkSummary
    {
        get => _specialNetworkSummary;
        private set => SetProperty(ref _specialNetworkSummary, value);
    }

    public string VpnSummary
    {
        get => _vpnSummary;
        private set => SetProperty(ref _vpnSummary, value);
    }

    public string SystemProxySummary
    {
        get => _systemProxySummary;
        private set => SetProperty(ref _systemProxySummary, value);
    }

    public string LocationWarningText
    {
        get => _locationWarningText;
        private set => SetProperty(ref _locationWarningText, value);
    }

    public bool HasLocationWarning
    {
        get => _hasLocationWarning;
        private set => SetProperty(ref _hasLocationWarning, value);
    }

    public string PauseBannerText
    {
        get => _pauseBannerText;
        private set => SetProperty(ref _pauseBannerText, value);
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set => SetProperty(ref _isPaused, value);
    }

    public string DataDirectoryText
    {
        get => _dataDirectoryText;
        private set => SetProperty(ref _dataDirectoryText, value);
    }

    public string LogsDirectoryText
    {
        get => _logsDirectoryText;
        private set => SetProperty(ref _logsDirectoryText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    // === 页面 1：校园网与防护配置属性 ===
    public bool SpecialNetworkEnabled
    {
        get => _workingConfig.SpecialNetwork.Enabled;
        set
        {
            if (_workingConfig.SpecialNetwork.Enabled != value)
            {
                _workingConfig.SpecialNetwork.Enabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PrimaryCampusSummaryText));
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public SpecialNetworkRuleEditor? SelectedSpecialRule
    {
        get => _selectedSpecialRule;
        set
        {
            if (SetProperty(ref _selectedSpecialRule, value))
            {
                DeleteSpecialRuleCommand.RaiseCanExecuteChanged();
                if (!_updatingPrimaryCampusSsids)
                    OnPropertyChanged(nameof(PrimaryCampusSsidsText));
                OnPropertyChanged(nameof(PrimaryCampusSummaryText));
            }
        }
    }

    private SpecialNetworkRuleEditor? GetPrimarySpecialRule() =>
        SelectedSpecialRule ?? SpecialNetworkRules.FirstOrDefault();

    /// <summary>首屏主校园网 Wi-Fi 名称快捷输入（双向代理当前选中的主规则）。</summary>
    public string PrimaryCampusSsidsText
    {
        get => GetPrimarySpecialRule()?.SsidsText ?? string.Empty;
        set
        {
            var incoming = value ?? string.Empty;
            var target = GetPrimarySpecialRule();
            if (target is null)
            {
                if (string.IsNullOrWhiteSpace(incoming))
                    return;

                target = new SpecialNetworkRuleEditor
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = "校园网",
                    Enabled = true,
                    ProbeTimeoutMs = 1200
                };
                _suppressAutoSaveDepth++;
                _updatingPrimaryCampusSsids = true;
                try
                {
                    SpecialNetworkRules.Add(target);
                    SelectedSpecialRule = target;
                }
                finally
                {
                    _updatingPrimaryCampusSsids = false;
                    _suppressAutoSaveDepth--;
                }
            }
            else if (SelectedSpecialRule is null)
            {
                _updatingPrimaryCampusSsids = true;
                try { SelectedSpecialRule = target; }
                finally { _updatingPrimaryCampusSsids = false; }
            }

            if (string.Equals(target.SsidsText, incoming, StringComparison.Ordinal))
                return;

            _updatingPrimaryCampusSsids = true;
            try
            {
                target.SsidsText = incoming;
            }
            finally
            {
                _updatingPrimaryCampusSsids = false;
            }
        }
    }

    public string PrimaryCampusSummaryText =>
        SettingsAutoSavePolicy.BuildPrimaryCampusSummary(SpecialNetworkEnabled, SpecialNetworkRules);

    public bool HasMultipleSpecialRules => SpecialNetworkRules.Count > 1;

    // === 页面 2：VPN 规则配置属性 ===
    public bool IsTrafficTakeoverMode
    {
        get => _workingConfig.VpnDetectionMode == VpnDetectionMode.TrafficTakeoverOnly;
        set
        {
            if (value && _workingConfig.VpnDetectionMode != VpnDetectionMode.TrafficTakeoverOnly)
            {
                _workingConfig.VpnDetectionMode = VpnDetectionMode.TrafficTakeoverOnly;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsProcessPresenceMode));
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public bool IsProcessPresenceMode
    {
        get => _workingConfig.VpnDetectionMode == VpnDetectionMode.ProcessPresenceTriggers;
        set
        {
            if (value && _workingConfig.VpnDetectionMode != VpnDetectionMode.ProcessPresenceTriggers)
            {
                _workingConfig.VpnDetectionMode = VpnDetectionMode.ProcessPresenceTriggers;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsTrafficTakeoverMode));
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public bool DetectSystemProxy
    {
        get => _workingConfig.VpnDetection.DetectSystemProxy;
        set
        {
            if (_workingConfig.VpnDetection.DetectSystemProxy != value)
            {
                _workingConfig.VpnDetection.DetectSystemProxy = value;
                OnPropertyChanged();
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public bool DetectVirtualAdapters
    {
        get => _workingConfig.VpnDetection.DetectVirtualAdapters;
        set
        {
            if (_workingConfig.VpnDetection.DetectVirtualAdapters != value)
            {
                _workingConfig.VpnDetection.DetectVirtualAdapters = value;
                OnPropertyChanged();
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public bool DetectProcesses
    {
        get => _workingConfig.VpnDetection.DetectProcesses;
        set
        {
            if (_workingConfig.VpnDetection.DetectProcesses != value)
            {
                _workingConfig.VpnDetection.DetectProcesses = value;
                OnPropertyChanged();
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public string NewProcessPattern
    {
        get => _newProcessPattern;
        set => SetProperty(ref _newProcessPattern, value);
    }

    public string NewProcessDisplayName
    {
        get => _newProcessDisplayName;
        set => SetProperty(ref _newProcessDisplayName, value);
    }

    public bool NewProcessForceTrigger
    {
        get => _newProcessForceTrigger;
        set => SetProperty(ref _newProcessForceTrigger, value);
    }

    // === 常规与外观配置属性 ===
    public bool IsAutoCloseConflictMode
    {
        get => _workingConfig.ConflictMode == ConflictActionMode.AutoCloseVpnAndClearProxy;
        set
        {
            if (value && _workingConfig.ConflictMode != ConflictActionMode.AutoCloseVpnAndClearProxy)
            {
                _workingConfig.ConflictMode = ConflictActionMode.AutoCloseVpnAndClearProxy;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsAlertOnlyConflictMode));
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public bool IsAlertOnlyConflictMode
    {
        get => _workingConfig.ConflictMode == ConflictActionMode.AlertOnly;
        set
        {
            if (value && _workingConfig.ConflictMode != ConflictActionMode.AlertOnly)
            {
                _workingConfig.ConflictMode = ConflictActionMode.AlertOnly;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsAutoCloseConflictMode));
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public bool PlayAlertSound
    {
        get => _workingConfig.PlayAlertSound;
        set
        {
            if (_workingConfig.PlayAlertSound != value)
            {
                _workingConfig.PlayAlertSound = value;
                OnPropertyChanged();
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public bool HideOnFullscreenOrGame
    {
        get => _workingConfig.AutoHide.HideOnFullscreenOrGame;
        set
        {
            if (_workingConfig.AutoHide.HideOnFullscreenOrGame != value)
            {
                _workingConfig.AutoHide.HideOnFullscreenOrGame = value;
                OnPropertyChanged();
                ScheduleAutoSave(debounced: false);
            }
        }
    }

    public bool EnableCustomBlockList
    {
        get => _workingConfig.AutoHide.EnableCustomBlockList;
        set
        {
            if (_workingConfig.AutoHide.EnableCustomBlockList == value) return;
            _workingConfig.AutoHide.EnableCustomBlockList = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }

    public FullscreenHideScope FullscreenScope
    {
        get => _workingConfig.AutoHide.FullscreenScope;
        set
        {
            if (_workingConfig.AutoHide.FullscreenScope == value) return;
            _workingConfig.AutoHide.FullscreenScope = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }

    public bool SilenceUrgentAlertsDuringAutoHide
    {
        get => _workingConfig.AutoHide.SilenceUrgentAlertsDuringAutoHide;
        set
        {
            if (_workingConfig.AutoHide.SilenceUrgentAlertsDuringAutoHide == value) return;
            _workingConfig.AutoHide.SilenceUrgentAlertsDuringAutoHide = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }

    public string ExcludedFullscreenProcessesText
    {
        get => _excludedFullscreenProcessesText;
        set
        {
            if (SetProperty(ref _excludedFullscreenProcessesText, value ?? string.Empty))
            {
                ScheduleAutoSave(debounced: true);
            }
        }
    }

    public IReadOnlyList<AutoHideOption<FullscreenHideScope>> FullscreenScopeOptions { get; } =
    [
        new(FullscreenHideScope.AnyScreen, "任意屏幕全屏时隐藏"),
        new(FullscreenHideScope.SameScreenAsFloatingWindow, "仅悬浮窗所在屏幕全屏时隐藏")
    ];

    public IReadOnlyList<AutoHideOption<AutoHideAppMatchMode>> AutoHideMatchModeOptions { get; } =
    [
        new(AutoHideAppMatchMode.WhenRunning, "运行即隐藏"),
        new(AutoHideAppMatchMode.WhenForeground, "仅前台隐藏")
    ];

    public ObservableCollection<AutoHideAppRuleEditor> AutoHideRules { get; } = new();
    public RelayCommand AddAutoHideRuleCommand { get; }
    public RelayCommand RemoveAutoHideRuleCommand { get; }

    public string NewAutoHidePattern
    {
        get => _newAutoHidePattern;
        set => SetProperty(ref _newAutoHidePattern, value);
    }

    public string NewAutoHideDisplayName
    {
        get => _newAutoHideDisplayName;
        set => SetProperty(ref _newAutoHideDisplayName, value);
    }

    public AutoHideAppMatchMode NewAutoHideMatchMode
    {
        get => _newAutoHideMatchMode;
        set => SetProperty(ref _newAutoHideMatchMode, value);
    }

    public bool IsAutoHiddenByApp
    {
        get => _isAutoHiddenByApp;
        private set => SetProperty(ref _isAutoHiddenByApp, value);
    }

    public string AutoHideSummary
    {
        get => _autoHideSummary;
        private set => SetProperty(ref _autoHideSummary, value);
    }

    public bool FloatingVisible
    {
        get => _workingConfig.FloatingWindow.IsVisible;
        set
        {
            if (_workingConfig.FloatingWindow.IsVisible == value) return;
            SetFloatingPreference(value, f => f.IsVisible, (f, v) => f.IsVisible = v);
            _setFloatingVisibleAction(value);
        }
    }

    public bool FloatingLockedClickThrough
    {
        get => _workingConfig.FloatingWindow.IsLockedClickThrough;
        set
        {
            if (_workingConfig.FloatingWindow.IsLockedClickThrough == value) return;
            SetFloatingPreference(value, f => f.IsLockedClickThrough, (f, v) => f.IsLockedClickThrough = v);
            _setFloatingLockedAction(value);
        }
    }

    public bool FloatingMiniMascotMode
    {
        get => _workingConfig.FloatingWindow.MiniMascotMode;
        set
        {
            if (_workingConfig.FloatingWindow.MiniMascotMode == value) return;
            SetFloatingPreference(value, f => f.MiniMascotMode, (f, v) => f.MiniMascotMode = v);
            _setFloatingMiniMascotModeAction(value);
        }
    }

    public bool MascotBubbleEnabled
    {
        get => _workingConfig.FloatingWindow.MascotBubbleEnabled;
        set
        {
            if (_workingConfig.FloatingWindow.MascotBubbleEnabled == value) return;
            SetFloatingPreference(value, f => f.MascotBubbleEnabled, (f, v) => f.MascotBubbleEnabled = v);
            _setMascotBubbleEnabledAction(value);
        }
    }

    public double FloatingOpacity
    {
        get => _workingConfig.FloatingWindow.Opacity;
        set
        {
            double clamped = Math.Clamp(value, 0.35, 1.0);
            if (Math.Abs(_workingConfig.FloatingWindow.Opacity - clamped) > 0.001)
            {
                _workingConfig.FloatingWindow.Opacity = clamped;
                lock (_autoSaveGate)
                {
                    _pendingFloatingOpacity = clamped;
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(FloatingOpacityPercentText));
                _previewFloatingOpacityAction(clamped);
                ScheduleAutoSave(debounced: true);
            }
        }
    }

    public string FloatingOpacityPercentText => $"{(int)Math.Round(FloatingOpacity * 100)}%";

    private void SetFloatingPreference<T>(T value, Func<FloatingWindowSettings, T> get, Action<FloatingWindowSettings, T> set,
        [CallerMemberName] string property = "")
    {
        if (EqualityComparer<T>.Default.Equals(get(_workingConfig.FloatingWindow), value)) return;
        set(_workingConfig.FloatingWindow, value);
        OnPropertyChanged(property);
        _ = UpdatePreferenceAsync(config => set(config.FloatingWindow, value));
    }

    public double MascotScale
    {
        get => _workingConfig.FloatingWindow.MascotScale;
        set
        {
            var clamped = MascotInteractionPolicy.ClampScale(value);
            if (Math.Abs(_workingConfig.FloatingWindow.MascotScale - clamped) <= 0.0001) return;
            _workingConfig.FloatingWindow.MascotScale = clamped;
            lock (_autoSaveGate)
            {
                _pendingMascotScale = clamped;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(MascotScalePercentText));
            ScheduleAutoSave(debounced: true);
        }
    }

    public string MascotScalePercentText => $"{MascotScale:P0}";

    public bool MascotEdgeDockEnabled
    {
        get => _workingConfig.FloatingWindow.MascotEdgeDockEnabled;
        set => SetFloatingPreference(value, f => f.MascotEdgeDockEnabled, (f, v) => f.MascotEdgeDockEnabled = v);
    }

    public bool IsPositionLocked
    {
        get => _workingConfig.FloatingWindow.IsPositionLocked;
        set => SetFloatingPreference(value, f => f.IsPositionLocked, (f, v) => f.IsPositionLocked = v);
    }

    public bool MascotWheelZoomEnabled
    {
        get => _workingConfig.FloatingWindow.MascotWheelZoomEnabled;
        set => SetFloatingPreference(value, f => f.MascotWheelZoomEnabled, (f, v) => f.MascotWheelZoomEnabled = v);
    }

    public bool MascotPhysicsFeedbackEnabled
    {
        get => _workingConfig.FloatingWindow.MascotPhysicsFeedbackEnabled;
        set => SetFloatingPreference(value, f => f.MascotPhysicsFeedbackEnabled, (f, v) => f.MascotPhysicsFeedbackEnabled = v);
    }

    public bool MascotTaskbarWalkEnabled
    {
        get => _workingConfig.FloatingWindow.MascotTaskbarWalkEnabled;
        set => SetFloatingPreference(value, f => f.MascotTaskbarWalkEnabled, (f, v) => f.MascotTaskbarWalkEnabled = v);
    }

    public bool MascotBodyZoneInteractionEnabled
    {
        get => _workingConfig.FloatingWindow.MascotBodyZoneInteractionEnabled;
        set => SetFloatingPreference(value, f => f.MascotBodyZoneInteractionEnabled, (f, v) => f.MascotBodyZoneInteractionEnabled = v);
    }

    public bool MascotGoldenSpinEnabled
    {
        get => _workingConfig.FloatingWindow.MascotGoldenSpinEnabled;
        set => SetFloatingPreference(value, f => f.MascotGoldenSpinEnabled, (f, v) => f.MascotGoldenSpinEnabled = v);
    }

    public bool MascotClickSoundEnabled
    {
        get => _workingConfig.FloatingWindow.MascotClickSoundEnabled;
        set => SetFloatingPreference(value, f => f.MascotClickSoundEnabled, (f, v) => f.MascotClickSoundEnabled = v);
    }

    public bool MascotHourlyCareEnabled
    {
        get => _workingConfig.FloatingWindow.MascotHourlyCareEnabled;
        set => SetFloatingPreference(value, f => f.MascotHourlyCareEnabled, (f, v) => f.MascotHourlyCareEnabled = v);
    }

    public bool MascotStatusGlowEnabled
    {
        get => _workingConfig.FloatingWindow.MascotStatusGlowEnabled;
        set => SetFloatingPreference(value, f => f.MascotStatusGlowEnabled, (f, v) => f.MascotStatusGlowEnabled = v);
    }

    public bool MascotQuickNetworkMenuEnabled
    {
        get => _workingConfig.FloatingWindow.MascotQuickNetworkMenuEnabled;
        set => SetFloatingPreference(value, f => f.MascotQuickNetworkMenuEnabled, (f, v) => f.MascotQuickNetworkMenuEnabled = v);
    }

    public event Action? FloatingPreferencesChanged;

    public void OpenMascotSoundDirectory() => OpenDirectory(Views.Controls.MascotClickSound.DirectoryPath, "桌宠音效目录");

    public int PollingIntervalSeconds
    {
        get => Math.Clamp((int)Math.Round(_workingConfig.PollingIntervalMs / 1000.0), 1, 10);
        set
        {
            int clamped = Math.Clamp(value, 1, 10);
            if (_workingConfig.PollingIntervalMs != clamped * 1000)
            {
                _workingConfig.PollingIntervalMs = clamped * 1000;
                OnPropertyChanged();
                ScheduleAutoSave(debounced: true);
            }
        }
    }

    public int DebounceConfirmMs
    {
        get => Math.Clamp(_workingConfig.DebounceConfirmMs, 300, 500);
        set
        {
            int clamped = Math.Clamp(value, 300, 500);
            if (_workingConfig.DebounceConfirmMs != clamped)
            {
                _workingConfig.DebounceConfirmMs = clamped;
                OnPropertyChanged();
                ScheduleAutoSave(debounced: true);
            }
        }
    }

    public bool AutoStartEnabled
    {
        get => _workingConfig.AutoStartEnabled;
        private set
        {
            if (_workingConfig.AutoStartEnabled != value)
            {
                _workingConfig.AutoStartEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    private string _autoStartStatusText = "正在查询计划任务…";
    public string AutoStartStatusText
    {
        get => _autoStartStatusText;
        private set => SetProperty(ref _autoStartStatusText, value);
    }

    public bool KeepAliveWatchdogEnabled
    {
        get => _workingConfig.KeepAliveWatchdogEnabled;
        set
        {
            if (_workingConfig.KeepAliveWatchdogEnabled == value)
                return;
            _workingConfig.KeepAliveWatchdogEnabled = value;
            OnPropertyChanged();
            ScheduleAutoSave(debounced: false);
        }
    }

    // === 日志过滤 ===
    public IReadOnlyList<AutoHideOption<string>> LogFilterOptions { get; } =
        [new("全部", "全部"), new("Info", "信息"), new("Warning", "警告"), new("Action", "操作"), new("Error", "错误")];

    public string LogFilterSeverity
    {
        get => _logFilterSeverity;
        set
        {
            if (SetProperty(ref _logFilterSeverity, value))
            {
                ApplyLogFilter();
            }
        }
    }

    public bool HasConflict { get; private set; }
    public bool NetworkConnected { get; private set; }
    public string NetworkDetail { get; private set; } = string.Empty;
    public VpnDetectionState VpnState { get; private set; }
    public string ScanTime { get; private set; } = string.Empty;

    public string DiagnosticSummaryText =>
        $"高级诊断明细 · 物理网卡 {ActivePhysicalAdapters.Count} / VPN 网卡 {ActiveVpnAdapters.Count} / 命中进程 {MatchedVpnProcesses.Count}";

    public string PreemptiveLockSummary { get; private set; } = string.Empty;
    public string ConflictModeSummary { get; private set; } = string.Empty;

    private void UpdateDefenseSummary(AppConfig applied)
    {
        PreemptiveLockSummary = applied.PreemptiveLock.Enabled ? "事前锁定：已开启" : "事前锁定：已关闭";
        ConflictModeSummary = applied.ConflictMode == ConflictActionMode.AlertOnly
            ? "事后兜底：仅置顶强提醒" : "事后兜底：自动关闭 VPN 并清理代理";
        OnPropertyChanged(nameof(PreemptiveLockSummary));
        OnPropertyChanged(nameof(ConflictModeSummary));
    }

    public void ApplySnapshot(GuardStateSnapshot snapshot)
    {
        AutoHideSummary = snapshot.IsAutoHiddenByApp
            ? $"当前悬浮窗与桌宠已自动隐藏（{snapshot.AutoHideReasonText}）"
            : string.Empty;
        IsAutoHiddenByApp = snapshot.IsAutoHiddenByApp;
        HasConflict = snapshot.OverallStatus is GuardOverallStatus.ConflictAlert or GuardOverallStatus.EscalatedAlert or GuardOverallStatus.ConflictAutoHandling;
        NetworkConnected = snapshot.SpecialNetwork.IsConnected;
        NetworkDetail = NetworkConnected
            ? string.Join(" · ", snapshot.SpecialNetwork.MatchedRuleNames.Concat(snapshot.SpecialNetwork.MatchedReasons))
            : $"活动物理网卡  {snapshot.SpecialNetwork.ActivePhysicalAdapters.Count}";
        OnPropertyChanged(nameof(NetworkDetail));
        VpnState = snapshot.Vpn.State;
        ScanTime = snapshot.Timestamp.LocalDateTime.ToString("HH:mm:ss");
        OnPropertyChanged(nameof(HasConflict));
        OnPropertyChanged(nameof(NetworkConnected));
        OnPropertyChanged(nameof(VpnState));
        OnPropertyChanged(nameof(ScanTime));
        OverallStatusBadge = snapshot.OverallStatus switch
        {
            GuardOverallStatus.Safe => "安全守护中",
            GuardOverallStatus.Paused => "已临时暂停",
            GuardOverallStatus.ConflictAutoHandling => snapshot.ActiveOrRecentConflict?.Outcome == ConflictResolutionOutcome.AutoClosedSuccess
                ? "已自动阻断冲突" : "正在处置冲突",
            GuardOverallStatus.ConflictAlert => "冲突告警（仅强提醒）",
            GuardOverallStatus.EscalatedAlert => "冲突熔断告警（需人工介入）",
            _ => "运行中"
        };

        SpecialNetworkSummary = snapshot.SpecialNetwork.SummaryText;
        VpnSummary = snapshot.Vpn.SummaryText;

        var p = snapshot.Vpn.SystemProxy;
        if (p.IsEnabled)
        {
            var parts = new List<string>();
            if (p.ProxyEnableFlag && !string.IsNullOrWhiteSpace(p.ProxyServer))
            {
                parts.Add($"代理服务器: {p.ProxyServer}");
            }
            if (!string.IsNullOrWhiteSpace(p.AutoConfigUrl))
            {
                parts.Add($"PAC: {p.AutoConfigUrl}");
            }
            SystemProxySummary = parts.Count > 0 ? $"已开启（{string.Join("；", parts)}）" : "已开启";
        }
        else
        {
            SystemProxySummary = "未启用";
        }

        HasLocationWarning = snapshot.SpecialNetwork.LocationPermissionRestricted;
        LocationWarningText = snapshot.SpecialNetwork.LocationPermissionHint
            ?? "检测到 Windows 定位权限关闭，无法读取 Wi-Fi SSID，建议开启定位权限或补充 IP 网段/网关/DNS 规则。";

        IsPaused = snapshot.IsPaused;
        PauseBannerText = snapshot.IsPaused && snapshot.PauseUntil.HasValue
            ? $"监控已暂停，将于 {snapshot.PauseUntil.Value.LocalDateTime:HH:mm:ss} 自动恢复"
            : string.Empty;

        DataDirectoryText = snapshot.DataDirectory;
        LogsDirectoryText = snapshot.LogsDirectory;
        AutoStartEnabled = snapshot.AutoStartScheduledTaskEnabled;
        AutoStartStatusText = snapshot.AutoStartStatusText;
        OnPropertyChanged(nameof(PreemptiveLockEnabled));
        OnPropertyChanged(nameof(LockWifiEnabled));
        OnPropertyChanged(nameof(LockWiredEnabled));
        OnPropertyChanged(nameof(LockOnVpnStandby));
        OnPropertyChanged(nameof(PreemptiveLock));
        OnPropertyChanged(nameof(ManualWiredIsolationButtonText));
        OnPropertyChanged(nameof(HasSkippedWildcardSsids));
        OnPropertyChanged(nameof(SkippedWildcardSsidsText));
        OnPropertyChanged(nameof(WiredAutoDetectSummary));
        OnPropertyChanged(nameof(HasMultipleWiredAdapters));
        OnPropertyChanged(nameof(WiredAdapterOptions));
        OnPropertyChanged(nameof(SelectedWiredAdapterId));
        var applied = _coordinator.CurrentConfig;
        RefreshKnownVpnPrograms(snapshot.PreemptiveLock, applied.PreemptiveLock.KnownVpnExecutablePaths);

        ReplaceCollection(ActivePhysicalAdapters, snapshot.SpecialNetwork.ActivePhysicalAdapters);
        ReplaceCollection(ActiveVpnAdapters, snapshot.Vpn.ActiveVpnAdapters);
        ReplaceCollection(MatchedVpnProcesses, snapshot.Vpn.MatchedProcesses);
        OnPropertyChanged(nameof(DiagnosticSummaryText));
        UpdateDefenseSummary(applied);
    }

    // === 全局串行防抖自动保存与强制 Flush 引擎 ===

    private void RunOnUi(Action action)
    {
        if (_uiContext is null || ReferenceEquals(SynchronizationContext.Current, _uiContext))
            action();
        else
            _uiContext.Post(_ => action(), null);
    }

    private void NotifyPendingAutoSaveChanged() => RunOnUi(() =>
    {
        OnPropertyChanged(nameof(HasPendingAutoSave));
        OnPropertyChanged(nameof(HasPendingChanges));
    });

    private void CancelDebounceTimerLocked()
    {
        if (_debounceCts is { } cts)
        {
            _debounceCts = null;
            _hasDebouncePending = false;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void CancelHintTimerLocked()
    {
        if (_hintCts is { } cts)
        {
            _hintCts = null;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private bool HasUnsavedDraftLocked() => _draftRevision != _savedRevision;

    private void ShowSavingHint()
    {
        lock (_autoSaveGate)
        {
            CancelHintTimerLocked();
        }
        RunOnUi(() =>
        {
            if (HasUpdateMirrorValidationHint)
            {
                IsAutoSaveError = true;
                AutoSaveHintText = UpdateMirrorValidationHint;
                IsAutoSaveHintVisible = true;
                return;
            }
            IsAutoSaveError = false;
            AutoSaveHintText = "正在保存…";
            IsAutoSaveHintVisible = true;
        });
    }

    private void ShowValidationErrorHint(string message)
    {
        lock (_autoSaveGate)
        {
            CancelHintTimerLocked();
        }
        RunOnUi(() =>
        {
            IsAutoSaveError = true;
            AutoSaveHintText = message;
            IsAutoSaveHintVisible = true;
        });
    }

    private void ShowSaveErrorHint(string message)
    {
        lock (_autoSaveGate)
        {
            CancelHintTimerLocked();
        }
        var text = string.IsNullOrWhiteSpace(message) ? "保存失败" : $"保存失败：{message}";
        RunOnUi(() =>
        {
            IsAutoSaveError = true;
            AutoSaveHintText = text;
            IsAutoSaveHintVisible = true;
        });
    }

    private void ShowSavedHint()
    {
        CancellationTokenSource? hintCts = null;
        lock (_autoSaveGate)
        {
            CancelHintTimerLocked();
            if (!_closing && _savedHintDuration > TimeSpan.Zero)
            {
                hintCts = new CancellationTokenSource();
                _hintCts = hintCts;
            }
        }

        RunOnUi(() =>
        {
            IsAutoSaveError = false;
            AutoSaveHintText = "✓ 已自动保存";
            IsAutoSaveHintVisible = true;
        });

        if (hintCts is not null)
            _ = RunSavedHintFadeAsync(hintCts);
    }

    private async Task RunSavedHintFadeAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(_savedHintDuration, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            lock (_autoSaveGate)
            {
                if (ReferenceEquals(_hintCts, cts))
                    _hintCts = null;
            }
            cts.Dispose();
        }

        RunOnUi(() =>
        {
            if (!IsAutoSaveError && !HasPendingAutoSave && !HasUpdateMirrorValidationHint)
                IsAutoSaveHintVisible = false;
        });
    }

    private void ScheduleAutoSave(bool debounced)
    {
        if (_restoringDraft || _suppressAutoSaveDepth > 0)
            return;

        CancellationTokenSource? debounceCts = null;
        lock (_autoSaveGate)
        {
            if (_closing)
                return;

            _draftRevision++;
            CancelDebounceTimerLocked();

            if (debounced && _autoSaveDebounce > TimeSpan.Zero)
            {
                debounceCts = new CancellationTokenSource();
                _debounceCts = debounceCts;
                _hasDebouncePending = true;
            }
            else
            {
                _hasDebouncePending = false;
            }
        }

        NotifyPendingAutoSaveChanged();

        if (debounceCts is not null)
        {
            _ = RunDebouncedSaveAsync(debounceCts);
        }
        else
        {
            _ = FlushAutoSaveAsync();
        }
    }

    private async Task RunDebouncedSaveAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(_autoSaveDebounce, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            lock (_autoSaveGate)
            {
                if (ReferenceEquals(_debounceCts, cts))
                {
                    _debounceCts = null;
                    _hasDebouncePending = false;
                }
            }
            cts.Dispose();
        }

        await FlushAutoSaveAsync();
    }

    /// <summary>取消待执行的防抖计时器；若有未落盘改动或正在写盘，串行等待本次落盘完成。</summary>
    public async Task<OperationResult> FlushAutoSaveAsync()
    {
        lock (_autoSaveGate)
        {
            CancelDebounceTimerLocked();
            _hasDebouncePending = false;
            if (_closing)
                return OperationResult.Fail("正在退出");
        }

        NotifyPendingAutoSaveChanged();

        await _writes.WaitAsync();
        try
        {
            bool hasUnsaved;
            OperationResult lastResult;
            lock (_autoSaveGate)
            {
                if (_closing)
                    return OperationResult.Fail("正在退出");
                hasUnsaved = HasUnsavedDraftLocked();
                lastResult = _lastWriteResult;
            }

            if (!hasUnsaved)
                return lastResult;

            return await PersistDraftUnderLockAsync().ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
            NotifyPendingAutoSaveChanged();
        }
    }

    /// <summary>退出前先强制 Flush 所有待存更改，再关闭写入闸门。</summary>
    public async Task FinishWritesAsync()
    {
        lock (_autoSaveGate)
        {
            CancelDebounceTimerLocked();
            CancelHintTimerLocked();
        }

        await _writes.WaitAsync().ConfigureAwait(false);
        try
        {
            bool shouldFlush;
            lock (_autoSaveGate)
            {
                shouldFlush = !_closing && HasUnsavedDraftLocked();
            }

            if (shouldFlush)
                await PersistDraftUnderLockAsync().ConfigureAwait(false);

            lock (_autoSaveGate)
            {
                _closing = true;
            }
        }
        finally
        {
            _writes.Release();
            NotifyPendingAutoSaveChanged();
        }
    }

    private async Task<OperationResult> PersistDraftUnderLockAsync()
    {
        long snapshotRevision;
        double? pendingOpacity;
        double? pendingMascotScale;
        string[] removedPaths;

        lock (_autoSaveGate)
        {
            snapshotRevision = _draftRevision;
            pendingOpacity = _pendingFloatingOpacity;
            pendingMascotScale = _pendingMascotScale;
            removedPaths = _removedVpnPaths.ToArray();
            _activeWriteCount++;
        }

        NotifyPendingAutoSaveChanged();
        ShowSavingHint();

        try
        {
            var latest = _coordinator.CurrentConfig;
            var mirrorValid = GitHubMirrorCatalog.TryNormalizeCustomMirrorPrefix(
                _workingConfig.Update.CustomMirrorPrefix, out var normalizedMirror, out _);

            var draft = _workingConfig.Clone();
            draft.Update = new UpdateSettings
            {
                AutoCheckOnStartup = _workingConfig.Update.AutoCheckOnStartup,
                IncludePrerelease = _workingConfig.Update.IncludePrerelease,
                DownloadRouteMode = _workingConfig.Update.DownloadRouteMode,
                CustomMirrorPrefix = mirrorValid ? normalizedMirror : latest.Update.CustomMirrorPrefix,
                SkippedVersion = latest.Update.SkippedVersion
            };
            draft.ThemeMode = latest.ThemeMode;
            draft.AutoStartEnabled = latest.AutoStartEnabled;
            draft.HasCompletedOnboarding = latest.HasCompletedOnboarding;
            draft.FloatingWindow = latest.FloatingWindow.Copy();

            var floatingChanged = false;
            if (pendingOpacity.HasValue)
            {
                draft.FloatingWindow.Opacity = pendingOpacity.Value;
                floatingChanged = true;
            }
            if (pendingMascotScale.HasValue)
            {
                draft.FloatingWindow.MascotScale = pendingMascotScale.Value;
                floatingChanged = true;
            }

            draft.SpecialNetwork.Rules = SpecialNetworkRules.Select(r => r.ToModel()).ToList();
            draft.VpnDetection.ProcessRules = ProcessRules.Select(p => p.ToModel()).ToList();
            draft.AutoHide.CustomBlockRules = AutoHideRules.Select(rule => rule.ToModel()).ToList();
            draft.AutoHide.ExcludedFullscreenProcesses = SplitFullscreenExclusions().ToList();
            draft.AutoHideOnFullscreen = draft.AutoHide.HideOnFullscreenOrGame;
            draft.Normalize();

            var result = await _coordinator.UpdateConfigAsync(draft, removedVpnPaths: removedPaths).ConfigureAwait(false);

            lock (_autoSaveGate)
            {
                _lastWriteResult = result;
                if (result.Success)
                {
                    _savedRevision = snapshotRevision;
                    if (snapshotRevision == _draftRevision)
                        _removedVpnPaths.Clear();
                    if (pendingOpacity.HasValue && _pendingFloatingOpacity.HasValue
                        && Math.Abs(_pendingFloatingOpacity.Value - pendingOpacity.Value) < 0.0001)
                        _pendingFloatingOpacity = null;
                    if (pendingMascotScale.HasValue && _pendingMascotScale.HasValue
                        && Math.Abs(_pendingMascotScale.Value - pendingMascotScale.Value) < 0.0001)
                        _pendingMascotScale = null;
                }
            }

            if (result.Success)
            {
                var saved = _coordinator.CurrentConfig;
                RunOnUi(() =>
                {
                    // 严禁重建规则集合或回写编辑中的输入字符串，避免光标跳动与输入法中断。
                    RefreshKnownVpnPrograms(PreemptiveLock, saved.PreemptiveLock.KnownVpnExecutablePaths);
                    UpdateDefenseSummary(saved);
                    if (floatingChanged)
                        FloatingPreferencesChanged?.Invoke();
                });
            }

            var currentMirrorValid = GitHubMirrorCatalog.TryNormalizeCustomMirrorPrefix(
                _workingConfig.Update.CustomMirrorPrefix, out _, out var currentMirrorError);
            var currentMirrorHint = currentMirrorValid
                ? string.Empty
                : (currentMirrorError ?? "请填写 https:// 开头的加速地址。");
            RunOnUi(() => UpdateMirrorValidationHint = currentMirrorHint);

            if (!result.Success)
            {
                ShowSaveErrorHint(result.Message);
                RunOnUi(() => StatusMessage = $"保存失败：{result.Message}");
            }
            else if (!currentMirrorValid)
            {
                ShowValidationErrorHint(currentMirrorHint);
            }
            else
            {
                ShowSavedHint();
            }

            return result;
        }
        finally
        {
            lock (_autoSaveGate)
            {
                _activeWriteCount--;
            }
            NotifyPendingAutoSaveChanged();
        }
    }

    private async Task<OperationResult> WriteAsync(Func<Task<OperationResult>> write)
    {
        lock (_autoSaveGate)
        {
            if (_closing) return OperationResult.Fail("正在退出");
            _activeWriteCount++;
        }

        NotifyPendingAutoSaveChanged();
        await _writes.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_autoSaveGate)
            {
                if (_closing) return OperationResult.Fail("正在退出");
            }
            var result = await write().ConfigureAwait(false);
            lock (_autoSaveGate)
            {
                _lastWriteResult = result;
            }
            return result;
        }
        finally
        {
            lock (_autoSaveGate)
            {
                _activeWriteCount--;
            }
            _writes.Release();
            NotifyPendingAutoSaveChanged();
        }
    }

    public Task<OperationResult> UpdatePreferenceAsync(Action<AppConfig> mutator, bool syncConflict = false) =>
        WriteAsync(async () =>
        {
            var config = _coordinator.CurrentConfig;
            var beforeOpacity = config.FloatingWindow.Opacity;
            var beforeScale = config.FloatingWindow.MascotScale;
            mutator(config);
            var opacityMutated = Math.Abs(config.FloatingWindow.Opacity - beforeOpacity) > 0.0001;
            var scaleMutated = Math.Abs(config.FloatingWindow.MascotScale - beforeScale) > 0.0001;

            var result = await _coordinator.UpdateConfigAsync(config).ConfigureAwait(false);
            var saved = _coordinator.CurrentConfig;

            double? keepOpacity;
            double? keepScale;
            lock (_autoSaveGate)
            {
                if (opacityMutated) _pendingFloatingOpacity = null;
                if (scaleMutated) _pendingMascotScale = null;
                keepOpacity = _pendingFloatingOpacity;
                keepScale = _pendingMascotScale;
            }

            var syncedFloating = saved.FloatingWindow.Copy();
            if (keepOpacity.HasValue) syncedFloating.Opacity = keepOpacity.Value;
            if (keepScale.HasValue) syncedFloating.MascotScale = keepScale.Value;
            _workingConfig.FloatingWindow = syncedFloating;
            _workingConfig.HasCompletedOnboarding = saved.HasCompletedOnboarding;

            RunOnUi(() =>
            {
                OnPropertyChanged(nameof(FloatingVisible));
                OnPropertyChanged(nameof(FloatingLockedClickThrough));
                OnPropertyChanged(nameof(FloatingMiniMascotMode));
                OnPropertyChanged(nameof(MascotBubbleEnabled));
                OnPropertyChanged(nameof(FloatingOpacity));
                OnPropertyChanged(nameof(FloatingOpacityPercentText));
                OnPropertyChanged(nameof(MascotScale));
                OnPropertyChanged(nameof(MascotScalePercentText));
                OnPropertyChanged(nameof(MascotEdgeDockEnabled));
                OnPropertyChanged(nameof(IsPositionLocked));
                OnPropertyChanged(nameof(MascotWheelZoomEnabled));
                OnPropertyChanged(nameof(MascotPhysicsFeedbackEnabled));
                OnPropertyChanged(nameof(MascotTaskbarWalkEnabled));
                OnPropertyChanged(nameof(MascotBodyZoneInteractionEnabled));
                OnPropertyChanged(nameof(MascotGoldenSpinEnabled));
                OnPropertyChanged(nameof(MascotClickSoundEnabled));
                OnPropertyChanged(nameof(MascotHourlyCareEnabled));
                OnPropertyChanged(nameof(MascotStatusGlowEnabled));
                OnPropertyChanged(nameof(MascotQuickNetworkMenuEnabled));
                FloatingPreferencesChanged?.Invoke();

                if (syncConflict)
                {
                    _workingConfig.ConflictMode = saved.ConflictMode;
                    UpdateDefenseSummary(saved);
                    OnPropertyChanged(nameof(IsAutoCloseConflictMode));
                    OnPropertyChanged(nameof(IsAlertOnlyConflictMode));
                }

                if (!result.Success)
                {
                    StatusMessage = result.Message;
                    ShowSaveErrorHint(result.Message);
                }
                else if (!HasUpdateMirrorValidationHint)
                {
                    ShowSavedHint();
                }
            });

            return result;
        });

    public PreemptiveLockStatus PreemptiveLock => _coordinator.CurrentSnapshot.PreemptiveLock;
    public string ManualWiredIsolationButtonText => PreemptiveLock.IsWiredIsolated ? "恢复有线网通行" : "一键隔离有线网";
    public string WiredAutoDetectSummary
    {
        get
        {
            var items = _coordinator.GetPhysicalWiredAdapters();
            return items.Count switch
            {
                0 => "当前未检测到物理有线网口，接入后自动生效",
                1 => $"已自动识别有线网口：{items[0].Name}（{items[0].Description}）",
                _ => $"已检测到 {items.Count} 张物理有线网口，默认自动保护全部"
            };
        }
    }
    public bool HasMultipleWiredAdapters => _coordinator.GetPhysicalWiredAdapters().Count >= 2;
    public IReadOnlyList<AutoHideOption<string>> WiredAdapterOptions =>
        [
            new(string.Empty, "自动保护全部物理有线网口（推荐）"),
            .. _coordinator.GetPhysicalWiredAdapters().Select(a =>
                new AutoHideOption<string>(a.Id, string.IsNullOrWhiteSpace(a.Description) ? a.Name : $"{a.Name}（{a.Description}）"))
        ];
    public string SelectedWiredAdapterId
    {
        get => _workingConfig.PreemptiveLock.SelectedWiredAdapterId ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (!string.Equals(_workingConfig.PreemptiveLock.SelectedWiredAdapterId, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _workingConfig.PreemptiveLock.SelectedWiredAdapterId = normalized;
                OnPropertyChanged();
                ScheduleAutoSave(debounced: false);
            }
        }
    }
    public bool HasSkippedWildcardSsids => PreemptiveLock.SkippedWildcardSsids.Count > 0;
    public string SkippedWildcardSsidsText => HasSkippedWildcardSsids
        ? $"已跳过通配符 SSID（系统 WLAN 过滤仅支持精确名称，建议补充精确 SSID）：{string.Join("、", PreemptiveLock.SkippedWildcardSsids)}"
        : string.Empty;

    public Task<OperationResult> UnlockAllNetworkLocksAsync() => _coordinator.UnlockAllNetworkLocksAsync();

    public AppConfig GetCurrentConfigSnapshot() => _coordinator.CurrentConfig.Clone();

    private void ReloadRuleEditors()
    {
        ReplaceCollection(SpecialNetworkRules, _workingConfig.SpecialNetwork.Rules.Select(SpecialNetworkRuleEditor.FromModel));
        ReplaceCollection(ProcessRules, _workingConfig.VpnDetection.ProcessRules.Select(VpnProcessRuleEditor.FromModel));
        SelectedSpecialRule = SpecialNetworkRules.FirstOrDefault();
    }

    public void RefreshAfterOnboardingSave()
    {
        var saved = _coordinator.CurrentConfig;
        _restoringDraft = true;
        try
        {
            _workingConfig.SpecialNetwork.Rules = saved.SpecialNetwork.Rules;
            _workingConfig.VpnDetection.ProcessRules = saved.VpnDetection.ProcessRules;
            _workingConfig.PreemptiveLock.KnownVpnExecutablePaths = saved.PreemptiveLock.KnownVpnExecutablePaths.ToList();
            foreach (var path in saved.PreemptiveLock.KnownVpnExecutablePaths)
                _removedVpnPaths.Remove(path);
            ReloadRuleEditors();
            RefreshKnownVpnPrograms(PreemptiveLock, saved.PreemptiveLock.KnownVpnExecutablePaths);
            RefreshAdapterInventory();
            OnPropertyChanged(nameof(PrimaryCampusSsidsText));
            OnPropertyChanged(nameof(PrimaryCampusSummaryText));
            OnPropertyChanged(nameof(HasMultipleSpecialRules));
        }
        finally { _restoringDraft = false; }
    }

    public void DiscardPendingChanges()
    {
        lock (_autoSaveGate)
        {
            CancelDebounceTimerLocked();
            CancelHintTimerLocked();
            _savedRevision = _draftRevision;
            _pendingFloatingOpacity = null;
            _pendingMascotScale = null;
        }

        _restoringDraft = true;
        try
        {
            _workingConfig = _coordinator.CurrentConfig.Clone();
            UpdateDefenseSummary(_workingConfig);
            ReloadRuleEditors();
            ReplaceCollection(AutoHideRules, _workingConfig.AutoHide.CustomBlockRules.Select(AutoHideAppRuleEditor.FromModel));
            _excludedFullscreenProcessesText = string.Join(", ", _workingConfig.AutoHide.ExcludedFullscreenProcesses);
            NewProcessPattern = NewProcessDisplayName = NewAutoHidePattern = NewAutoHideDisplayName = string.Empty;
            NewProcessForceTrigger = false;
            NewAutoHideMatchMode = default;
            _removedVpnPaths.Clear();
            UpdateMirrorValidationHint = string.Empty;
            IsAutoSaveError = false;
            AutoSaveHintText = string.Empty;
            IsAutoSaveHintVisible = false;
            RefreshKnownVpnPrograms(PreemptiveLock);
            RefreshAdapterInventory();
            _previewFloatingOpacityAction(FloatingOpacity);
            StatusMessage = "已恢复已保存配置";
            OnPropertyChanged(string.Empty);
        }
        finally { _restoringDraft = false; }
    }

    public bool IsDarkTheme
    {
        get => (System.Windows.Application.Current is not null ? ThemeManager.Mode : _workingConfig.ThemeMode) == AppThemeMode.Dark;
        set { if (value) ChangeTheme(AppThemeMode.Dark); }
    }

    public bool IsLightTheme
    {
        get => (System.Windows.Application.Current is not null ? ThemeManager.Mode : _workingConfig.ThemeMode) == AppThemeMode.Light;
        set { if (value) ChangeTheme(AppThemeMode.Light); }
    }

    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand OpenOnboardingCommand { get; }
    public event Action? OpenOnboardingRequested;

    private void ApplyTheme(AppThemeMode mode)
    {
        _workingConfig.ThemeMode = mode;
        if (System.Windows.Application.Current is not null)
            ThemeManager.Apply(mode);
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
    }

    public async void ChangeTheme(AppThemeMode mode)
    {
        var currentMode = System.Windows.Application.Current is not null ? ThemeManager.Mode : _workingConfig.ThemeMode;
        if (currentMode == mode) return;
        var revision = ++_themeRevision;
        ApplyTheme(mode);
        var result = await UpdatePreferenceAsync(config => config.ThemeMode = mode);
        if (revision != _themeRevision) return;
        if (!result.Success) ApplyTheme(_coordinator.CurrentConfig.ThemeMode);
        StatusMessage = result.Success ? "主题已自动保存" : $"主题保存失败：{result.Message}";
    }

    public void AppendLog(GuardLogEntry entry)
    {
        if (_allCachedLogs.Any(log => log.Sequence == entry.Sequence)) return;
        _allCachedLogs.Add(entry);
        while (_allCachedLogs.Count > 200)
        {
            VisibleLogs.Remove(_allCachedLogs[0]);
            _allCachedLogs.RemoveAt(0);
        }

        if (MatchesLogFilter(entry))
        {
            VisibleLogs.Insert(0, entry);
            while (VisibleLogs.Count > 200)
            {
                VisibleLogs.RemoveAt(VisibleLogs.Count - 1);
            }
        }
    }

    public void ReloadLogs()
    {
        _allCachedLogs.Clear();
        _allCachedLogs.AddRange(_coordinator.GetRecentLogs(200));
        ApplyLogFilter();
    }

    public void RefreshAdapterInventory()
    {
        var items = _coordinator.GetAllNetworkAdapters();
        AllNetworkAdapters.Clear();
        foreach (var item in items)
        {
            var pendingOverride = _workingConfig.VpnDetection.AdapterOverrides
                .FirstOrDefault(o => string.Equals(o.MatchKey, item.Id, StringComparison.OrdinalIgnoreCase)
                                  || string.Equals(o.MatchKey, item.Name, StringComparison.OrdinalIgnoreCase));
            AllNetworkAdapters.Add(new NetworkAdapterInventoryRow(item, pendingOverride?.Action ?? item.CurrentOverride));
        }
    }

    /// <summary>
    /// 供“一键提取当前连接的网络信息”对话框回填选中项到当前规则并立即自动保存。
    /// </summary>
    public void ApplyCapturedNetworkToSelectedRule(
        IEnumerable<string> ssids,
        IEnumerable<string> cidrs,
        IEnumerable<string> gateways,
        IEnumerable<string> dnsSuffixes)
    {
        SpecialNetworkRuleEditor rule;
        _suppressAutoSaveDepth++;
        try
        {
            if (SelectedSpecialRule is null)
            {
                AddSpecialRule();
            }

            rule = SelectedSpecialRule!;
            rule.SsidsText = MergeTokens(rule.SsidsText, ssids);
            rule.CidrSubnetsText = MergeTokens(rule.CidrSubnetsText, cidrs);
            rule.DefaultGatewaysText = MergeTokens(rule.DefaultGatewaysText, gateways);
            rule.DnsSuffixesText = MergeTokens(rule.DnsSuffixesText, dnsSuffixes);
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }

        OnPropertyChanged(nameof(PrimaryCampusSsidsText));
        OnPropertyChanged(nameof(PrimaryCampusSummaryText));
        StatusMessage = $"已将当前实测网络参数填入规则“{rule.Name}”并自动保存。";
        ScheduleAutoSave(debounced: false);
    }

    /// <summary>
    /// 供“从当前运行进程列表勾选添加”对话框批量添加进程规则并立即自动保存。
    /// </summary>
    public void AddSelectedProcesses(IEnumerable<RunningProcessCandidate> selected)
    {
        int added = 0;
        _suppressAutoSaveDepth++;
        try
        {
            foreach (var item in selected)
            {
                var pattern = item.ProcessName.Trim();
                if (string.IsNullOrWhiteSpace(pattern))
                    continue;

                bool exists = ProcessRules.Any(r =>
                    string.Equals(r.Pattern.Trim(), pattern, StringComparison.OrdinalIgnoreCase));
                if (exists)
                    continue;

                ProcessRules.Add(new VpnProcessRuleEditor
                {
                    Pattern = pattern,
                    DisplayName = string.IsNullOrWhiteSpace(item.SampleWindowTitle)
                        ? pattern
                        : $"{pattern} ({item.SampleWindowTitle})",
                    Enabled = true,
                    ForceTriggerByProcess = false,
                    IsBuiltIn = false
                });
                added++;
            }
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }

        StatusMessage = added > 0
            ? $"已添加 {added} 个进程规则并自动保存。"
            : "所选进程均已在监控名单中。";

        if (added > 0)
            ScheduleAutoSave(debounced: false);
    }

    public CurrentNetworkProfileSnapshot CaptureCurrentPhysicalNetworks() =>
        _coordinator.CaptureCurrentPhysicalNetworks();

    public IReadOnlyList<RunningProcessCandidate> GetRunningProcessCandidates() =>
        _coordinator.GetRunningProcessCandidates();

    public IReadOnlyList<RunningProcessCandidate> GetAutoHideProcessCandidates(bool forExclusions)
    {
        var existing = (forExclusions
                ? SplitFullscreenExclusions()
                : AutoHideRules.Where(r => r.MatchMode == NewAutoHideMatchMode).Select(r => r.Pattern))
            .Select(AppConfig.NormalizeAutoHideProcessName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return GetRunningProcessCandidates().Select(candidate => new RunningProcessCandidate
        {
            ProcessName = candidate.ProcessName,
            InstanceCount = candidate.InstanceCount,
            SampleWindowTitle = candidate.SampleWindowTitle,
            ExecutablePath = candidate.ExecutablePath,
            AlreadyMonitored = existing.Contains(AppConfig.NormalizeAutoHideProcessName(candidate.ProcessName))
        }).ToArray();
    }

    public void AddSelectedAutoHideProcesses(IEnumerable<RunningProcessCandidate> candidates)
    {
        int added;
        _suppressAutoSaveDepth++;
        try
        {
            added = candidates.Count(candidate => AddAutoHideRule(candidate.ProcessName, string.Empty, NewAutoHideMatchMode));
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }

        StatusMessage = added > 0 ? $"已添加 {added} 个隐藏软件并自动保存。" : "所选软件已在名单中。";
        if (added > 0)
            ScheduleAutoSave(debounced: false);
    }

    public void AddSelectedFullscreenExclusions(IEnumerable<RunningProcessCandidate> candidates)
    {
        var names = SplitFullscreenExclusions().Concat(candidates.Select(candidate => candidate.ProcessName))
            .Select(AppConfig.NormalizeAutoHideProcessName).Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var next = string.Join(", ", names);
        if (string.Equals(_excludedFullscreenProcessesText, next, StringComparison.Ordinal))
            return;

        _suppressAutoSaveDepth++;
        try
        {
            ExcludedFullscreenProcessesText = next;
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }

        ScheduleAutoSave(debounced: false);
    }

    private IEnumerable<string> SplitFullscreenExclusions() =>
        ExcludedFullscreenProcessesText.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void AddManualAutoHideRule()
    {
        if (AppConfig.NormalizeAutoHideProcessName(NewAutoHidePattern).Length == 0)
        {
            StatusMessage = "请先填写程序名，例如 GenshinImpact 或 obs*。";
            return;
        }
        if (!AddAutoHideRule(NewAutoHidePattern, NewAutoHideDisplayName, NewAutoHideMatchMode))
        {
            StatusMessage = "这个程序名和隐藏时机已在名单中。";
            return;
        }
        NewAutoHidePattern = NewAutoHideDisplayName = string.Empty;
        StatusMessage = "已添加隐藏软件并自动保存。";
    }

    private bool AddAutoHideRule(string pattern, string displayName, AutoHideAppMatchMode mode)
    {
        var name = AppConfig.NormalizeAutoHideProcessName(pattern);
        if (name.Length == 0 || AutoHideRules.Any(rule => rule.MatchMode == mode
            && string.Equals(AppConfig.NormalizeAutoHideProcessName(rule.Pattern), name, StringComparison.OrdinalIgnoreCase)))
            return false;
        AutoHideRules.Add(new AutoHideAppRuleEditor { Pattern = pattern.Trim(), DisplayName = displayName.Trim(), MatchMode = mode });
        return true;
    }

    private void AddSpecialRule()
    {
        var editor = new SpecialNetworkRuleEditor
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"专门网络规则 {SpecialNetworkRules.Count + 1}",
            Enabled = true,
            ProbeTimeoutMs = 1200
        };
        SpecialNetworkRules.Add(editor);
        SelectedSpecialRule = editor;
    }

    private void DeleteSelectedSpecialRule()
    {
        if (SelectedSpecialRule is null)
        {
            return;
        }

        int idx = SpecialNetworkRules.IndexOf(SelectedSpecialRule);
        SpecialNetworkRules.Remove(SelectedSpecialRule);
        SelectedSpecialRule = SpecialNetworkRules.Count > 0
            ? SpecialNetworkRules[Math.Min(idx, SpecialNetworkRules.Count - 1)]
            : null;
    }

    private void AddManualProcessRule()
    {
        var pattern = NewProcessPattern.Trim();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            StatusMessage = "请输入进程名或通配符（例如 clash* 或 mihomo.exe）。";
            return;
        }

        if (ProcessRules.Any(r => string.Equals(r.Pattern.Trim(), pattern, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"监控名单中已存在规则“{pattern}”。";
            return;
        }

        ProcessRules.Add(new VpnProcessRuleEditor
        {
            Pattern = pattern,
            DisplayName = string.IsNullOrWhiteSpace(NewProcessDisplayName) ? pattern : NewProcessDisplayName.Trim(),
            Enabled = true,
            ForceTriggerByProcess = NewProcessForceTrigger,
            IsBuiltIn = false
        });

        NewProcessPattern = string.Empty;
        NewProcessDisplayName = string.Empty;
        NewProcessForceTrigger = false;
        StatusMessage = $"已添加进程规则“{pattern}”并自动保存。";
    }

    private void RestoreDefaultProcessRules()
    {
        var defaults = AppConfig.CreateDefaultProcessRules();
        int added = 0;
        _suppressAutoSaveDepth++;
        try
        {
            foreach (var item in defaults)
            {
                if (!ProcessRules.Any(p => string.Equals(p.Pattern, item.Pattern, StringComparison.OrdinalIgnoreCase)))
                {
                    ProcessRules.Add(VpnProcessRuleEditor.FromModel(item));
                    added++;
                }
            }
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }

        StatusMessage = added > 0 ? $"已补全 {added} 条内置 VPN 进程预设并自动保存。" : "内置预设已完整存在。";
        if (added > 0)
            ScheduleAutoSave(debounced: false);
    }

    private void SetAdapterOverride(object? parameter)
    {
        if (parameter is not Tuple<NetworkAdapterInventoryRow, AdapterOverrideAction> tuple)
        {
            return;
        }

        var (row, action) = tuple;
        bool changed = row.CurrentOverride != action;
        row.CurrentOverride = action;

        _workingConfig.VpnDetection.AdapterOverrides.RemoveAll(o =>
            string.Equals(o.MatchKey, row.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.MatchKey, row.Name, StringComparison.OrdinalIgnoreCase));

        if (action != AdapterOverrideAction.Auto)
        {
            _workingConfig.VpnDetection.AdapterOverrides.Add(new AdapterOverrideRule
            {
                MatchKey = !string.IsNullOrWhiteSpace(row.Id) ? row.Id : row.Name,
                DisplayName = $"{row.Name} ({row.Description})",
                Action = action
            });
        }

        StatusMessage = $"已将网卡“{row.Name}”标记为“{row.OverrideDisplayText}”并自动保存。";
        if (changed)
            ScheduleAutoSave(debounced: false);
    }

    /// <summary>兼容入口：委托到全局串行自动保存 Flush。</summary>
    public Task SaveCurrentConfigAsync() => FlushAutoSaveAsync();

    public Task<OperationResult> SetAutoStartAsync(bool enabled) =>
        WriteAsync(async () =>
        {
            var result = await _coordinator.SetAutoStartAsync(enabled).ConfigureAwait(false);
            if (!result.Success)
                ShowSaveErrorHint(result.Message);
            else if (!HasUpdateMirrorValidationHint)
                ShowSavedHint();
            return result;
        });

    private async Task ToggleAutoStartAsync()
    {
        bool target = !AutoStartEnabled;
        var result = await SetAutoStartAsync(target);
        var snapshot = _coordinator.CurrentSnapshot;
        AutoStartEnabled = snapshot.AutoStartScheduledTaskEnabled;
        AutoStartStatusText = snapshot.AutoStartStatusText;
        StatusMessage = result.Success ? result.Message : $"设置开机自启失败：{result.Message}";
    }

    private async Task ForceScanAsync()
    {
        StatusMessage = "正在重新扫描网络与 VPN 状态...";
        var snap = await _coordinator.ForceScanNowAsync();
        ApplySnapshot(snap);
        RefreshAdapterInventory();
        StatusMessage = $"扫描完成（{snap.Timestamp.LocalDateTime:HH:mm:ss}）";
    }

    private async Task EmergencyClearProxyAsync()
    {
        var result = await _coordinator.EmergencyClearSystemProxyAsync();
        StatusMessage = result.Success ? $"代理急救成功：{result.Message}" : $"代理急救失败：{result.Message}";
    }

    private async Task ManualCloseVpnAsync()
    {
        var result = await _coordinator.ExecuteManualCloseVpnAsync();
        StatusMessage = result.Success ? $"手动关闭 VPN 完成：{result.Message}" : $"手动关闭提示：{result.Message}";
    }

    private void OpenDataDirectory() => OpenDirectory(_coordinator.DataDirectory, "配置目录");

    private void OpenLogsDirectory() => OpenDirectory(_coordinator.LogsDirectory, "日志目录");

    private void OpenDirectory(string dir, string label)
    {
        try
        {
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法打开{label}：{ex.Message}";
        }
    }

    private void ApplyLogFilter()
    {
        VisibleLogs.Clear();
        for (int i = _allCachedLogs.Count - 1; i >= 0; i--)
        {
            if (MatchesLogFilter(_allCachedLogs[i]))
            {
                VisibleLogs.Add(_allCachedLogs[i]);
            }
        }
    }

    private bool MatchesLogFilter(GuardLogEntry entry)
    {
        if (string.Equals(LogFilterSeverity, "全部", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return string.Equals(entry.Severity.ToString(), LogFilterSeverity, StringComparison.OrdinalIgnoreCase);
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source)
        {
            target.Add(item);
        }
    }

    private static string MergeTokens(string existingText, IEnumerable<string> incoming)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var token in SplitTokens(existingText).Concat(incoming))
        {
            var cleaned = token.Trim();
            if (!string.IsNullOrWhiteSpace(cleaned) && set.Add(cleaned))
            {
                list.Add(cleaned);
            }
        }
        return string.Join(", ", list);
    }

    internal static List<string> SplitTokens(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new List<string>();
        }

        return raw
            .Split(new[] { ',', '，', ';', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public sealed class SpecialNetworkRuleEditor : ObservableObject
{
    private string _name = "校园网规则";
    private bool _enabled = true;
    private string _ssidsText = string.Empty;
    private string _cidrSubnetsText = string.Empty;
    private string _defaultGatewaysText = string.Empty;
    private string _dnsSuffixesText = string.Empty;
    private string _intranetProbeTarget = string.Empty;
    private int _probeTimeoutMs = 1200;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public bool Enabled
    {
        get => _enabled;
        set => SetProperty(ref _enabled, value);
    }

    public string SsidsText
    {
        get => _ssidsText;
        set => SetProperty(ref _ssidsText, value);
    }

    public string CidrSubnetsText
    {
        get => _cidrSubnetsText;
        set => SetProperty(ref _cidrSubnetsText, value);
    }

    public string DefaultGatewaysText
    {
        get => _defaultGatewaysText;
        set => SetProperty(ref _defaultGatewaysText, value);
    }

    public string DnsSuffixesText
    {
        get => _dnsSuffixesText;
        set => SetProperty(ref _dnsSuffixesText, value);
    }

    public string IntranetProbeTarget
    {
        get => _intranetProbeTarget;
        set => SetProperty(ref _intranetProbeTarget, value);
    }

    public int ProbeTimeoutMs
    {
        get => _probeTimeoutMs;
        set => SetProperty(ref _probeTimeoutMs, Math.Clamp(value, 300, 1500));
    }

    public static SpecialNetworkRuleEditor FromModel(SpecialNetworkRule m) => new()
    {
        Id = m.Id,
        Name = m.Name,
        Enabled = m.Enabled,
        SsidsText = string.Join(", ", m.Ssids),
        CidrSubnetsText = string.Join(", ", m.CidrSubnets),
        DefaultGatewaysText = string.Join(", ", m.DefaultGateways),
        DnsSuffixesText = string.Join(", ", m.DnsSuffixes),
        IntranetProbeTarget = m.IntranetProbeTarget ?? string.Empty,
        ProbeTimeoutMs = Math.Clamp(m.ProbeTimeoutMs, 300, 1500)
    };

    public SpecialNetworkRule ToModel() => new()
    {
        Id = Id,
        Name = string.IsNullOrWhiteSpace(Name) ? "未命名规则" : Name.Trim(),
        Enabled = Enabled,
        Ssids = MainWindowViewModel.SplitTokens(SsidsText),
        CidrSubnets = MainWindowViewModel.SplitTokens(CidrSubnetsText),
        DefaultGateways = MainWindowViewModel.SplitTokens(DefaultGatewaysText),
        DnsSuffixes = MainWindowViewModel.SplitTokens(DnsSuffixesText),
        IntranetProbeTarget = string.IsNullOrWhiteSpace(IntranetProbeTarget) ? null : IntranetProbeTarget.Trim(),
        ProbeTimeoutMs = Math.Clamp(ProbeTimeoutMs, 300, 1500)
    };
}

public sealed record AutoHideOption<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record KnownVpnProgramRow(string Name, string Path, string Status);

public sealed class AutoHideAppRuleEditor : ObservableObject
{
    private string _pattern = string.Empty;
    private string _displayName = string.Empty;
    private bool _enabled = true;
    private AutoHideAppMatchMode _matchMode;

    public string Pattern { get => _pattern; set => SetProperty(ref _pattern, value); }
    public string DisplayName { get => _displayName; set => SetProperty(ref _displayName, value); }
    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }
    public AutoHideAppMatchMode MatchMode { get => _matchMode; set => SetProperty(ref _matchMode, value); }

    public static AutoHideAppRuleEditor FromModel(AutoHideAppRule rule) => new()
    {
        Pattern = rule.Pattern, DisplayName = rule.DisplayName, Enabled = rule.Enabled, MatchMode = rule.MatchMode
    };

    public AutoHideAppRule ToModel() => new()
    {
        Pattern = Pattern, DisplayName = DisplayName, Enabled = Enabled, MatchMode = MatchMode
    };
}

public sealed class VpnProcessRuleEditor : ObservableObject
{
    private string _pattern = string.Empty;
    private string _displayName = string.Empty;
    private bool _enabled = true;
    private bool _forceTriggerByProcess;

    public string Pattern
    {
        get => _pattern;
        set => SetProperty(ref _pattern, value);
    }

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public bool Enabled
    {
        get => _enabled;
        set => SetProperty(ref _enabled, value);
    }

    public bool ForceTriggerByProcess
    {
        get => _forceTriggerByProcess;
        set => SetProperty(ref _forceTriggerByProcess, value);
    }

    public bool IsBuiltIn { get; set; }

    public string SourceTag => IsBuiltIn ? "内置" : "自定义";

    public static VpnProcessRuleEditor FromModel(VpnProcessRule m) => new()
    {
        Pattern = m.Pattern,
        DisplayName = string.IsNullOrWhiteSpace(m.DisplayName) ? m.Pattern : m.DisplayName,
        Enabled = m.Enabled,
        ForceTriggerByProcess = m.ForceTriggerByProcess,
        IsBuiltIn = m.IsBuiltIn
    };

    public VpnProcessRule ToModel() => new()
    {
        Pattern = Pattern.Trim(),
        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? Pattern.Trim() : DisplayName.Trim(),
        Enabled = Enabled,
        ForceTriggerByProcess = ForceTriggerByProcess,
        IsBuiltIn = IsBuiltIn
    };
}

public sealed class NetworkAdapterInventoryRow : ObservableObject
{
    private AdapterOverrideAction _currentOverride;

    public NetworkAdapterInventoryRow(NetworkAdapterInventoryItem source, AdapterOverrideAction overrideAction)
    {
        Id = source.Id;
        Name = source.Name;
        Description = source.Description;
        InterfaceType = source.InterfaceType;
        OperationalStatus = source.OperationalStatus;
        IPv4Summary = source.IPv4Addresses.Count > 0 ? string.Join(", ", source.IPv4Addresses) : "-";
        EffectiveClassification = source.EffectiveClassification;
        _currentOverride = overrideAction;
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public string InterfaceType { get; }
    public string OperationalStatus { get; }
    public string IPv4Summary { get; }
    public string EffectiveClassification { get; }

    public AdapterOverrideAction CurrentOverride
    {
        get => _currentOverride;
        set
        {
            if (SetProperty(ref _currentOverride, value))
            {
                OnPropertyChanged(nameof(OverrideDisplayText));
            }
        }
    }

    public string OverrideDisplayText => CurrentOverride switch
    {
        AdapterOverrideAction.TreatAsVpn => "强制视为 VPN 网卡",
        AdapterOverrideAction.Ignore => "强制忽略此网卡",
        _ => "自动判定"
    };
}
