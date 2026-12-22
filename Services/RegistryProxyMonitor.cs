using System.ComponentModel;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Native;

namespace VpnCampusGuard.Services;

internal sealed class RegistryProxyMonitor : IDisposable
{
    private readonly GuardLogger _logger;
    private readonly object _lifetime = new();
    private readonly ManualResetEvent _stopEvent = new(false);
    private readonly Thread _thread;
    private bool _exited, _disposed;

    public RegistryProxyMonitor(GuardLogger logger)
    {
        _logger = logger;
        _thread = new Thread(Watch) { IsBackground = true, Name = "VpnCampusGuard.ProxyMonitor" };
        try { _thread.Start(); }
        catch { _stopEvent.Dispose(); throw; }
    }

    public event EventHandler? ProxySettingsChanged;

    private void Watch()
    {
        var lastError = 0;
        try
        {
            using var changeEvent = new ManualResetEvent(false);
            var signals = new WaitHandle[] { _stopEvent, changeEvent };
            while (!_stopEvent.WaitOne(0))
            {
                var status = RegistryNotifyNative.OpenCurrentUserKey(SystemProxyService.InternetSettingsPath, out var key);
                if (status == 0)
                {
                    try
                    {
                        while (!_stopEvent.WaitOne(0))
                        {
                            changeEvent.Reset();
                            status = RegistryNotifyNative.WatchLastSet(key, changeEvent.SafeWaitHandle);
                            if (status != 0)
                                break;
                            lastError = 0;
                            if (WaitHandle.WaitAny(signals) == 0)
                                return;
                            NotifyChanged();
                        }
                    }
                    finally { RegistryNotifyNative.RegCloseKey(key); }
                }

                if (status != 0 && status != lastError)
                {
                    lastError = status;
                    _logger.Write(LogSeverity.Warning, "系统代理", "无法监听注册表变更，将继续巡检。", new Win32Exception(status).Message);
                }
                if (_stopEvent.WaitOne(1000))
                    return;
            }
        }
        catch (Exception ex)
        {
            _logger.Write(LogSeverity.Warning, "系统代理", "代理注册表监听已停止。", ex.Message);
        }
        finally
        {
            lock (_lifetime)
            {
                _exited = true;
                _stopEvent.Dispose();
            }
        }
    }

    private void NotifyChanged()
    {
        if (ProxySettingsChanged is not { } handlers)
            return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception) { }
        }
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (!_exited)
                _stopEvent.Set();
        }
        // 等待超时时句柄仍由监听线程持有，退出时由该线程释放。
        if (Thread.CurrentThread != _thread)
            _thread.Join(2000);
    }
}
