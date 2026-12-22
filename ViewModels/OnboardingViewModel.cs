using System.Collections.ObjectModel;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.ViewModels;

public sealed class OnboardingViewModel : ObservableObject
{
    private int _step = 1;
    private AppConfig _config;
    private string _networkStatus = "还没设置校园网，目前不会自动拦截哦";
    private bool _networkConfigured;
    private readonly Action _finish;
    private readonly Action _skip;

    public OnboardingViewModel(AppConfig config, Action finish, Action skip)
    {
        _config = config;
        _finish = finish;
        _skip = skip;
        Refresh(config);
        PreviousCommand = new RelayCommand(() => Step = Math.Max(1, Step - 1));
        NextCommand = new RelayCommand(() => { if (Step == 5) _finish(); else Step = Math.Min(5, Step + 1); });
        SkipCommand = new RelayCommand(_skip);
    }

    public int Step { get => _step; set { if (SetProperty(ref _step, Math.Clamp(value, 1, 5))) { OnPropertyChanged(nameof(ProgressText)); OnPropertyChanged(nameof(IsStep1)); OnPropertyChanged(nameof(IsStep2)); OnPropertyChanged(nameof(IsStep3)); OnPropertyChanged(nameof(IsStep4)); OnPropertyChanged(nameof(IsStep5)); OnPropertyChanged(nameof(ReachedStep2)); OnPropertyChanged(nameof(ReachedStep3)); OnPropertyChanged(nameof(ReachedStep4)); OnPropertyChanged(nameof(ReachedStep5)); OnPropertyChanged(nameof(IsFirstStep)); OnPropertyChanged(nameof(IsNotFirstStep)); OnPropertyChanged(nameof(IsLastStep)); } } }
    public string ProgressText => $"第 {Step} 步 / 共 5 步";
    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool IsStep4 => Step == 4;
    public bool IsStep5 => Step == 5;
    public bool ReachedStep2 => Step >= 2;
    public bool ReachedStep3 => Step >= 3;
    public bool ReachedStep4 => Step >= 4;
    public bool ReachedStep5 => Step >= 5;
    public bool IsFirstStep => Step == 1;
    public bool IsNotFirstStep => Step > 1;
    public bool IsLastStep => Step == 5;
    public bool NetworkConfigured { get => _networkConfigured; private set => SetProperty(ref _networkConfigured, value); }
    public string NetworkStatus { get => _networkStatus; private set => SetProperty(ref _networkStatus, value); }
    public bool AutoStartEnabled => _config.AutoStartEnabled;
    public bool IsDarkTheme => _config.ThemeMode == AppThemeMode.Dark;
    public bool IsLightTheme => _config.ThemeMode == AppThemeMode.Light;
    public bool MiniMascotMode => _config.FloatingWindow.MiniMascotMode;
    public ObservableCollection<OnboardingWiredAdapter> WiredAdapters { get; } = new();
    public bool NoWiredAdapters => WiredAdapters.Count == 0;
    public RelayCommand PreviousCommand { get; }
    public RelayCommand NextCommand { get; }
    public RelayCommand SkipCommand { get; }
    public event Action<bool>? AutoStartChanged;
    public event Action<AppThemeMode>? ThemeChanged;
    public event Action<bool>? MiniMascotChanged;
    public event Action<WiredAdapterCandidate, bool>? WiredAdapterChanged;
    public event Action? CaptureNetworkRequested;
    public event Action? ManualNetworkRequested;
    public event Action? AddProcessRequested;
    public event Action? OpenDataDirectoryRequested;

    public void Refresh(AppConfig config, IReadOnlyList<WiredAdapterCandidate>? adapters = null)
    {
        _config = config;
        if (adapters is not null)
        {
            var next = adapters.Select(a => (a.Id, Label: FormatWiredLabel(a), a.IsManaged)).ToArray();
            bool same = next.Length == WiredAdapters.Count && next.Select((n, i) =>
                string.Equals(n.Id, WiredAdapters[i].Candidate.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(n.Label, WiredAdapters[i].Label, StringComparison.Ordinal)
                && n.IsManaged == WiredAdapters[i].IsManaged).All(x => x);
            if (!same)
            {
                WiredAdapters.Clear();
                foreach (var adapter in adapters)
                    WiredAdapters.Add(new OnboardingWiredAdapter(adapter, (item, managed) => WiredAdapterChanged?.Invoke(item, managed)));
                OnPropertyChanged(nameof(NoWiredAdapters));
            }
        }
        NetworkConfigured = OnboardingPolicy.HasValidSpecialNetworkRule(config);
        NetworkStatus = NetworkConfigured ? "已记住您的校园网，随时可以开始保护" : "还没设置校园网，目前不会自动拦截哦";
        OnPropertyChanged(nameof(AutoStartEnabled)); OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsLightTheme)); OnPropertyChanged(nameof(MiniMascotMode));
    }
    public void RequestCapture() => CaptureNetworkRequested?.Invoke();
    public void RequestManual() => ManualNetworkRequested?.Invoke();
    public void RequestProcess() => AddProcessRequested?.Invoke();
    public void OpenDataDirectory() => OpenDataDirectoryRequested?.Invoke();
    public void SetAutoStart(bool value) => AutoStartChanged?.Invoke(value);
    public void SetTheme(AppThemeMode value) { _config.ThemeMode = value; OnPropertyChanged(nameof(IsDarkTheme)); OnPropertyChanged(nameof(IsLightTheme)); ThemeChanged?.Invoke(value); }
    public void SetMascot(bool value) { _config.FloatingWindow.MiniMascotMode = value; OnPropertyChanged(nameof(MiniMascotMode)); MiniMascotChanged?.Invoke(value); }
    internal static string FormatWiredLabel(WiredAdapterCandidate c) =>
        $"{c.Name} · {c.Description} · {(c.IsLockedByGuard ? "已锁住" : c.IsUp ? "已连接" : "未插线")}";
}

public sealed class OnboardingWiredAdapter : ObservableObject
{
    private bool _isManaged;
    private readonly Action<WiredAdapterCandidate, bool> _changed;
    public OnboardingWiredAdapter(WiredAdapterCandidate candidate, Action<WiredAdapterCandidate, bool> changed)
    { Candidate = candidate; _changed = changed; _isManaged = candidate.IsManaged; }
    public WiredAdapterCandidate Candidate { get; }
    public string Label => OnboardingViewModel.FormatWiredLabel(Candidate);
    public bool IsManaged { get => _isManaged; set { if (SetProperty(ref _isManaged, value)) _changed(Candidate, value); } }
}
