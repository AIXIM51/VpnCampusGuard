using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Win32.SafeHandles;
using VpnCampusGuard.Contracts;

namespace VpnCampusGuard.Services;

internal sealed class ProcessWatchdogService(GuardLogger logger, string[] startupArgs) : IDisposable
{
    internal const string SingleInstanceMutexName = @"Local\VpnCampusGuard_SingleInstance_Mutex";
    private const int WindowSeconds = 60;
    private const int RestartLimit = 5;
    private readonly object _gate = new();
    private readonly long[] _history = ReadHistory(startupArgs);
    private EventWaitHandle? _exit;
    private Process? _child;
    private bool _shuttingDown;

    public async Task<OperationResult> SetEnabledAsync(bool enabled, CancellationToken token)
    {
        try
        {
            Process? previous;
            lock (_gate)
            {
                if (!enabled)
                {
                    SignalLocked();
                    return OperationResult.Ok("已关闭进程异常恢复。");
                }
                if (_shuttingDown || (_exit is not null && _child is { HasExited: false }))
                    return OperationResult.Ok("看门狗设置无需变更。");
                SignalLocked();
                previous = _child;
            }

            // 等上一任释放同名事件与互斥锁，再允许重新开启。
            if (previous is not null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await previous.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }

            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_shuttingDown)
                    return OperationResult.Ok("程序正在退出。");
                _child?.Dispose();
                _child = null;
                using var parent = Process.GetCurrentProcess();
                var name = ExitName(parent.Id);
                _exit = new EventWaitHandle(false, EventResetMode.ManualReset, name, out var created);
                if (!created)
                {
                    _exit.Dispose();
                    _exit = null;
                    throw new InvalidOperationException("正常退出事件仍被占用。");
                }
                var start = CreateStartInfo();
                Add(start, "--watchdog", "--parent-pid", Number(parent.Id), "--exit-event", name,
                    "--parent-start", Number(parent.StartTime.ToUniversalTime().Ticks));
                AddHistory(start, Recent(_history, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                _child = Process.Start(start) ?? throw new InvalidOperationException("未能创建看门狗进程。");
                logger.Write(LogSeverity.Info, "看门狗", $"已启动看门狗（PID {_child.Id}）。");
                return OperationResult.Ok("已启动看门狗。");
            }
        }
        catch (Exception ex) when ((ex is OperationCanceledException && !token.IsCancellationRequested)
            || ex is IOException or UnauthorizedAccessException || VpnDetector.IsProcessError(ex))
        {
            lock (_gate)
                SignalLocked();
            logger.Write(LogSeverity.Warning, "看门狗", "无法启动看门狗。", ex.Message);
            return OperationResult.Fail("看门狗启动失败，请查看日志。", ex.Message);
        }
    }

    public void SignalGracefulExit()
    {
        lock (_gate)
        {
            _shuttingDown = true;
            SignalLocked();
        }
    }

    public async Task StopAndWaitAsync(TimeSpan timeout)
    {
        SignalGracefulExit();
        Process? child;
        lock (_gate) child = _child;
        if (child is null)
            return;

        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            await child.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            logger.Write(LogSeverity.Warning, "看门狗", "等待看门狗退出超时，更新安装器会重试替换。");
        }
        catch (InvalidOperationException) { }
    }

    private void SignalLocked()
    {
        if (_exit is { } signal)
        {
            _exit = null;
            using (signal)
                signal.Set();
        }
    }

    public void Dispose()
    {
        SignalGracefulExit();
        lock (_gate)
        {
            _child?.Dispose();
            _child = null;
        }
    }

    public static Task RunWatchdogAsync(string[] args, GuardLogger logger, CancellationToken sessionEnding) =>
        Task.Run(() => RunWatchdog(args, logger, sessionEnding));

    private static void RunWatchdog(string[] args, GuardLogger logger, CancellationToken sessionEnding)
    {
        if (!int.TryParse(Value(args, "--parent-pid"), out int pid) || pid <= 0
            || !string.Equals(Value(args, "--exit-event"), ExitName(pid), StringComparison.Ordinal)
            || !long.TryParse(Value(args, "--parent-start"), out long parentStart))
            return;
        try
        {
            using var unique = new Mutex(false, $@"Local\VpnCampusGuard_Watchdog_{pid}", out var first);
            if (!first)
                return;
            using var parent = Process.GetProcessById(pid);
            var parentHandle = parent.SafeHandle;
            if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != parentStart
                || !string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return;
            if (!EventWaitHandle.TryOpenExisting(ExitName(pid), out var exit))
                return;

            using (exit)
            using (var processExit = new ProcessWaitHandle(parentHandle))
            {
                var stopSignals = new WaitHandle[] { exit, sessionEnding.WaitHandle };
                if (WaitHandle.WaitAny([exit, sessionEnding.WaitHandle, processExit]) != 2)
                    return;

                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var history = Recent(ReadHistory(args), now);
                logger.Write(LogSeverity.Warning, "看门狗", $"主进程异常终止（PID {pid}，退出码 {parent.ExitCode}）。");
                if (history.Length >= RestartLimit)
                {
                    logger.Write(LogSeverity.Error, "看门狗", "60 秒内已自动重启 5 次，停止自动拉起。");
                    return;
                }

                int delay = history.Length switch { 0 => 1500, 1 => 3000, _ => 5000 };
                if (WaitHandle.WaitAny(stopSignals, delay) != WaitHandle.WaitTimeout || IsMainInstanceRunning()
                    || WaitHandle.WaitAny(stopSignals, 0) != WaitHandle.WaitTimeout)
                    return;

                now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var start = CreateStartInfo();
                Add(start, "--minimized", "--recovered");
                AddHistory(start, [.. Recent(history, now), now]);
                using var recovered = Process.Start(start) ?? throw new InvalidOperationException("未能重新启动主进程。");
                logger.Write(LogSeverity.Action, "看门狗", $"已重新启动主进程（PID {recovered.Id}）。");
            }
        }
        catch (ArgumentException)
        {
            // 看门狗启动前主进程已经退出，无法验证 PID 对应的进程。
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || VpnDetector.IsProcessError(ex))
        {
            logger.Write(LogSeverity.Warning, "看门狗", "等待或恢复主进程失败。", ex.Message);
        }
    }

    private static bool IsMainInstanceRunning()
    {
        if (!Mutex.TryOpenExisting(SingleInstanceMutexName, out var mutex))
            return false;
        using (mutex)
        {
            if (!TryAcquire(mutex))
                return true;
            mutex.ReleaseMutex();
            return false;
        }
    }

    internal static bool TryAcquire(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private static ProcessStartInfo CreateStartInfo()
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径。");
        return new ProcessStartInfo(processPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // 仅定位可执行文件所在目录以启动自身，运行时配置与日志统一由 AppPaths 写入用户主目录。
            WorkingDirectory = Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory
        };
    }

    private static string ExitName(int pid) => $@"Local\VpnCampusGuard_GracefulExit_{pid}";

    private static string? Value(string[] args, string name)
    {
        int index = Array.FindIndex(args, arg => string.Equals(arg, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static long[] Recent(long[] history, long now) => history.Where(time => time > now - WindowSeconds && time <= now).ToArray();

    private static long[] ReadHistory(string[] args)
    {
        if (!int.TryParse(Value(args, "--restart-count"), out int count) || count is <= 0 or > RestartLimit
            || !long.TryParse(Value(args, "--window-start"), out long start) || start <= 0)
            return [];
        var times = Value(args, "--restart-times")?.Split(',', RestartLimit + 1);
        if (times?.Length != count)
            return Enumerable.Repeat(start, count).ToArray();
        var history = new long[count];
        for (int i = 0; i < count; i++)
            if (!long.TryParse(times[i], out history[i]) || history[i] < start || (i > 0 && history[i] < history[i - 1]))
                return Enumerable.Repeat(start, count).ToArray();
        return history[0] == start ? history : Enumerable.Repeat(start, count).ToArray();
    }

    private static void AddHistory(ProcessStartInfo start, long[] history) =>
        Add(start, "--restart-count", Number(history.Length), "--window-start", Number(history.FirstOrDefault()),
            "--restart-times", string.Join(",", history.Select(Number)));

    private static void Add(ProcessStartInfo start, params string[] args)
    {
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
    }

    // 等待包装不拥有句柄；外层 Process 持有原始句柄直到等待结束。
    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process) =>
            SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }
}
