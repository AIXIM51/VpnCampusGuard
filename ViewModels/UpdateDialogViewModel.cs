using System.Diagnostics;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Services;

namespace VpnCampusGuard.ViewModels;

internal sealed class UpdateDialogViewModel : ObservableObject
{
    private readonly UpdateReleaseInfo _release;
    private readonly UpdateService _service;
    private readonly UpdateSettings _settings;
    private readonly Func<string, string, AppDistributionKind, Task<OperationResult>> _apply;
    private readonly Func<Task<OperationResult>> _skip;
    private readonly Task _cleanup;
    private readonly CancellationToken _shutdown;
    private CancellationTokenSource? _download;
    private UpdateDownloadResult? _ready;
    private bool _isBusy;
    private bool _closed;
    private string _status;
    private string _progressText = string.Empty;
    private double _percentage;
    private bool _indeterminate;

    public UpdateDialogViewModel(UpdateReleaseInfo release, UpdateService service, UpdateSettings settings,
        Func<string, string, AppDistributionKind, Task<OperationResult>> apply, Func<Task<OperationResult>> skip, Task cleanup,
        CancellationToken shutdown)
    {
        _release = release;
        _service = service;
        _settings = settings;
        _apply = apply;
        _skip = skip;
        _cleanup = cleanup;
        _shutdown = shutdown;
        _status = HasUpdatePackage
            ? release.DistributionKind == AppDistributionKind.Installed
                ? "下载并核对文件后，你可以选择重启。更新会自动安装，再打开新版。"
                : "请把程序放在单独的文件夹里。确认重启后，更新会备份并替换这个文件夹里的内容。"
            : release.MissingPackageMessage;
        PrimaryCommand = new RelayCommand(() => _ = RunPrimaryAsync(), () => HasUpdatePackage && !IsBusy);
        SkipCommand = new AsyncRelayCommand(SkipAsync, () => !IsBusy && !IsDownloading);
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(), () => !IsBusy);
        BrowserCommand = new RelayCommand(OpenBrowser);
    }

    public string VersionText => $"{AppVersionInfo.DisplayVersion} → {_release.VersionDisplay}";
    public string Title => _release.Title;
    public string DistributionText => $"当前为{_release.DistributionLabel}";
    public bool HasUpdatePackage => _release.AssetAvailable && !string.IsNullOrWhiteSpace(_release.AssetFileName);
    public bool IsPrerelease => _release.IsPrerelease;
    public string PublishedText => _release.PublishedAt is { } date ? $"发布时间：{date.LocalDateTime:yyyy-MM-dd HH:mm}" : "发布时间：未提供";
    public string Notes => string.IsNullOrWhiteSpace(_release.Notes) ? "这次发布没有提供更新说明。" : _release.Notes;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }
    public double Percentage { get => _percentage; private set => SetProperty(ref _percentage, value); }
    public bool Indeterminate { get => _indeterminate; private set => SetProperty(ref _indeterminate, value); }
    public bool IsDownloading => _download is not null;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (SetProperty(ref _isBusy, value)) RefreshCommands(); }
    }
    public string PrimaryText => IsDownloading ? "取消下载" : _ready is null ? "下载并更新" : "立即重启并更新";
    public RelayCommand PrimaryCommand { get; }
    public AsyncRelayCommand SkipCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand BrowserCommand { get; }
    public event Action? CloseRequested;

    private async Task RunPrimaryAsync()
    {
        if (!HasUpdatePackage)
            return;
        if (_download is { } active)
        {
            active.Cancel();
            return;
        }
        if (_ready is { ReadyPackagePath: { } path, Sha256: { } hash, DistributionKind: { } kind })
        {
            IsBusy = true;
            Status = "正在准备重启并更新…";
            try
            {
                var result = await _apply(path, hash, kind);
                Status = result.Message;
            }
            catch (Exception)
            {
                Status = "没能启动更新程序。可以再试一次，或点击「在浏览器打开」。";
            }
            finally { IsBusy = false; }
            return;
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);
        _download = cancel;
        Percentage = 0;
        Indeterminate = true;
        ProgressText = string.Empty;
        Status = "正在准备下载…";
        RefreshCommands();
        try
        {
            await _cleanup.WaitAsync(cancel.Token);
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                if (_closed || !ReferenceEquals(_download, cancel) || cancel.IsCancellationRequested)
                    return;
                Status = value.Message;
                Indeterminate = !value.Percentage.HasValue;
                Percentage = value.Percentage ?? 0;
                var received = value.BytesReceived / 1048576d;
                ProgressText = value.TotalBytes is > 0
                    ? $"{received:F1} MB / {value.TotalBytes.Value / 1048576d:F1} MB · {Percentage:F0}%"
                    : value.BytesReceived > 0 ? $"已下载 {received:F1} MB" : string.Empty;
            });
            var result = await _service.DownloadAndVerifyAsync(_release, _settings, progress, cancel.Token);
            if (_closed)
            {
                if (result.ReadyPackagePath is { } unused) UpdateService.TryDelete(unused);
                return;
            }
            _ready = result.ReadyPackagePath is null ? null : result;
            Status = result.Message;
            Percentage = _ready is null ? 0 : 100;
            if (_ready is null) ProgressText = string.Empty;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Status = "已取消下载，可以再试一次。";
            ProgressText = string.Empty;
            Percentage = 0;
        }
        catch (Exception)
        {
            Status = "下载没有完成。可以再试一次，或点击「在浏览器打开」。";
            ProgressText = string.Empty;
            Percentage = 0;
        }
        finally
        {
            _download = null;
            Indeterminate = false;
            RefreshCommands();
        }
    }

    private async Task SkipAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _skip();
            if (result.Success) CloseRequested?.Invoke();
            else Status = $"没能保存跳过设置：{result.Message}";
        }
        catch (Exception) { Status = "没能保存跳过设置，请稍后再试。"; }
        finally { IsBusy = false; }
    }

    private void OpenBrowser()
    {
        try
        {
            var url = string.IsNullOrWhiteSpace(_release.HtmlUrl) ? AppVersionInfo.ReleasesPageUrl : _release.HtmlUrl;
            using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Status = "没能打开浏览器，请手动访问 GitHub 发布页。";
        }
    }

    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(PrimaryText));
        PrimaryCommand.RaiseCanExecuteChanged();
        SkipCommand.RaiseCanExecuteChanged();
        CloseCommand.RaiseCanExecuteChanged();
    }

    public void OnClosed()
    {
        _closed = true;
        _download?.Cancel();
    }
}
