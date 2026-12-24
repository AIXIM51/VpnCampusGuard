using System.Net.NetworkInformation;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.Core;
using VpnCampusGuard.Native;
using VpnCampusGuard.Services;
using VpnCampusGuard.ViewModels;
using VpnCampusGuard.Views.Controls;

namespace VpnCampusGuard.Tests;

internal static partial class Program
{
    private static int _passed;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 3 && string.Equals(args[0], "--wfp-probe", StringComparison.Ordinal))
            return await RunWfpProbeAsync(args[1], args[2]).ConfigureAwait(false);

        var tests = new (string Name, Func<Task> Run)[]
        {
            ("WFP x64 ABI 布局", TestWfpLayout),
            ("WFP 动态会话内核联动（进程阻断 + 单接口双栈隔离 + DHCP 豁免 + DNS 刷新）", TestWfpKernelProbe),
            ("总览与设置原地切换、分类记忆和返回请求", TestSettingsNavigation),
            ("设置保存失败后保留草稿与当前分类", TestSettingsSaveFailure),
            ("设置草稿完整回滚并保留即时偏好", TestSettingsDraftDiscard),
            ("极简有线网口 UI（单卡隐藏下拉框 / 多卡 GUID 绑定 / 手动切换文案）", TestSimplifiedWiredSettingsUi),
            ("诊断摘要与防线状态摘要", TestDashboardSummaries),
            ("旧配置默认开启事前锁定", TestLegacyConfig),
            ("新手引导首启判定与旧配置兼容", TestOnboardingPolicy),
            ("账本脚本原子内容与特殊字符转义（含跃点重置与 DNS 刷新）", TestLedgerScript),
            ("写前记账失败回滚与解锁失败保留账本", TestWriteAheadFailureHandling),
            ("启动崩溃自愈（旧版禁用网口自愈 + 软隔离接管不覆盖原跃点）", TestCrashRecoverySelfHeal),
            ("正常退出 StopAsync 自动还原全部锁定与跃点", TestGracefulStopUnlock),
            ("Wi-Fi 去重、通配符跳过与禁用规则忽略", TestWifiFiltering),
            ("有线软隔离：跃点 9999 降级、失败回滚、原值还原与 DNS/代理恢复", TestWiredSoftIsolationMetricAndRollback),
            ("核心协调四大场景（双网热点分流 / 单网阻断 / 家用网线免隔离 / 手动一键隔离）", TestDualNetworkHotspotSplitAndConflictCoordination),
            ("手动解除在 VPN 会话内抑制回锁与重开恢复", TestManualSuppression),
            ("LockOnVpnStandby 开关与 GuardCoordinator 链路监听存活回归", TestStandbyAndCoordinatorMonitorLifetime),
            ("六图贴图池无相邻重复", TestMascotStickerPool),
            ("大肥鱼全状态台词与语义色", TestMascotPresentation),
            ("GIF 代表帧跳过异常画面", TestRepresentativeFrame),
            ("气泡开关与紧急保底策略", TestMascotBubbleFallback),
            ("免打扰旧配置迁移与新版双向同步", TestAutoHideConfigMigration),
            ("自定义隐藏规则与两种触发时机", TestAutoHideCustomRules),
            ("全屏排除白名单与多屏范围", TestAutoHideFullscreenScope),
            ("紧急告警穿透与免打扰彻底静默", TestAutoHideUrgentVisibility),
            ("版本单一源头与语义化格式校验", TestAppVersionInfo),
            ("更新：SemVer 2.0 优先级与非法标签", TestUpdateVersions),
            ("更新：国内镜像、自定义地址与线路顺序", TestUpdateRoutes),
            ("更新：多格式 SHA-256 校验表", TestUpdateChecksums),
            ("更新：双产物匹配、校验表与缺包提示", TestUpdateAssetSelection),
            ("更新：安装版故障转移，拦截 HTML、错误文件头和篡改", TestUpdateFailover),
            ("更新：便携版 ZIP 安全校验与故障转移", TestPortableUpdateValidation),
            ("更新：官方校验值优先，官方不可达时镜像交叉核验并防篡改", TestUpdateHashTrust),
            ("更新：正式版、测试版、跳过与旧配置", TestUpdateReleaseFiltering),
            ("更新：API 不可用时通过发布页与 Atom 查找", TestUpdateReleaseFallback),
            ("更新：下载取消后清理临时文件", TestUpdateCancellation),
            ("更新：形态识别、安装预检、脚本参数与缓存清理", TestUpdateInstaller),
            ("更新：便携版启动失败后完整回滚并重启旧版", TestUpdateRollback),
            ("更新：便携版全量替换、启动与清理", TestUpdateInstallSuccess),
            ("更新：安装版脚本和安装包被改动时拒绝执行", TestInstalledUpdateTamper),
            ("反向防护与旧配置、旧账本兼容", TestFirewallLegacyFiles),
            ("旧版 netsh 防火墙账本残留一次性自动清理", TestLegacyFirewallCleanup),
            ("校园网自动 WFP 封锁 VPN、名单热更新、缺失路径容错与离网解除", TestFirewallReconcile),
            ("WFP 规则仅存内存，不写账本与急救脚本", TestWfpNotPersisted),
            ("全方向手动解锁、防回锁与退出恢复（含 WFP）", TestFirewallEmergencyUnlock),
            ("WFP 路径保护与安全规则名", TestFirewallPathPolicy),
            ("下拉选项中文回退与反向封锁桌宠提示", TestFirewallPresentation),
        };
        foreach (var test in tests)
        {
            try { await test.Run(); _passed++; Console.WriteLine($"PASS {test.Name}"); }
            catch (Exception ex) { Console.Error.WriteLine($"FAIL {test.Name}: {ex}"); return 1; }
        }
        Console.WriteLine($"全部测试通过：{_passed}/{tests.Length}");
        return 0;
    }

    private static async Task<int> RunWfpProbeAsync(string host, string portText)
    {
        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
            return 2;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port).ConfigureAwait(false);
            Console.WriteLine("OK");
            return 0;
        }
        catch (SocketException ex)
        {
            Console.WriteLine($"SOCKET_ERROR:{(int)ex.SocketErrorCode}:{ex.SocketErrorCode}");
            return 1;
        }
        catch (Exception ex) when (ex.InnerException is SocketException socket)
        {
            Console.WriteLine($"SOCKET_ERROR:{(int)socket.SocketErrorCode}:{socket.SocketErrorCode}");
            return 1;
        }
    }

    private static Task TestWfpLayout()
    {
        Assert(Marshal.SizeOf<WfpNative.FWPM_DISPLAY_DATA0>() == 16);
        Assert(Marshal.SizeOf<WfpNative.FWP_BYTE_BLOB>() == 16);
        Assert(Marshal.SizeOf<WfpNative.FWPM_SESSION0>() == 72);
        Assert(Marshal.SizeOf<WfpNative.FWPM_SUBLAYER0>() == 72);
        Assert(Marshal.SizeOf<WfpNative.FWP_VALUE0>() == 16);
        Assert(Marshal.SizeOf<WfpNative.FWP_CONDITION_VALUE0>() == 16);
        Assert(Marshal.SizeOf<WfpNative.FWPM_FILTER_CONDITION0>() == 40);
        Assert(Marshal.SizeOf<WfpNative.FWPM_ACTION0>() == 20);
        Assert(Marshal.SizeOf<WfpNative.FWPM_FILTER0>() == 200);
        Assert(Marshal.OffsetOf<WfpNative.FWPM_FILTER0>(nameof(WfpNative.FWPM_FILTER0.RawContext)).ToInt32() == 152);
        Assert(Marshal.OffsetOf<WfpNative.FWPM_FILTER0>(nameof(WfpNative.FWPM_FILTER0.Reserved)).ToInt32() == 168);
        Assert(Marshal.OffsetOf<WfpNative.FWPM_FILTER0>(nameof(WfpNative.FWPM_FILTER0.FilterId)).ToInt32() == 176);
        Assert(Marshal.OffsetOf<WfpNative.FWPM_FILTER0>(nameof(WfpNative.FWPM_FILTER0.EffectiveWeight)).ToInt32() == 184);
        Assert(Marshal.SizeOf<IpHelperNative.MibIpInterfaceRow>() == 168);
        Assert(Marshal.OffsetOf<IpHelperNative.MibIpInterfaceRow>(nameof(IpHelperNative.MibIpInterfaceRow.Family)).ToInt32() == 0);
        Assert(Marshal.OffsetOf<IpHelperNative.MibIpInterfaceRow>(nameof(IpHelperNative.MibIpInterfaceRow.InterfaceLuid)).ToInt32() == 8);
        Assert(Marshal.OffsetOf<IpHelperNative.MibIpInterfaceRow>(nameof(IpHelperNative.MibIpInterfaceRow.UseAutomaticMetric)).ToInt32() == 44);
        Assert(Marshal.OffsetOf<IpHelperNative.MibIpInterfaceRow>(nameof(IpHelperNative.MibIpInterfaceRow.SitePrefixLength)).ToInt32() == 144);
        Assert(Marshal.OffsetOf<IpHelperNative.MibIpInterfaceRow>(nameof(IpHelperNative.MibIpInterfaceRow.Metric)).ToInt32() == 148);
        Assert(Marshal.OffsetOf<IpHelperNative.MibIpInterfaceRow>(nameof(IpHelperNative.MibIpInterfaceRow.NlMtu)).ToInt32() == 152);
        if (OperatingSystem.IsWindows())
        {
            Assert(IpHelperNative.TryConvertInterfaceIndexToLuid(1, out var loopbackLuid));
            Assert(IpHelperNative.TryGetInterfaceMetric(loopbackLuid, 2, out _, out var loopbackMetric));
            // Loopback IPv4 的 NlMtu 为 uint.MaxValue (4294967295)，Metric 远小于此，防止回归把 NlMtu 误读成 Metric。
            Assert(loopbackMetric < 10000);
        }
        return Task.CompletedTask;
    }

    private static async Task TestWfpKernelProbe()
    {
        if (!OperatingSystem.IsWindows() || !new WindowsPrincipal(WindowsIdentity.GetCurrent())
                .IsInRole(WindowsBuiltInRole.Administrator))
        {
            Console.WriteLine("SKIP WFP probe: administrator permission is required.");
            return;
        }

        var source = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
        {
            Console.WriteLine("SKIP WFP probe: test host was not found.");
            return;
        }

        var copy = Path.Combine(Path.GetDirectoryName(source)!, $"WfpProbe_{Guid.NewGuid():N}.exe");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            Assert(DnsNative.FlushResolverCache());
            Assert(IpHelperNative.TryConvertInterfaceIndexToLuid(1, out var loopbackLuid));
            Assert(IpHelperNative.TryGetInterfaceMetric(loopbackLuid, 2, out _, out _));

            File.Copy(source, copy);
            Assert((await RunWfpProbeProcessAsync(copy, port).ConfigureAwait(false)).ExitCode == 0);
            using var blocker = new WfpNative();
            var ruleName = NetshNetworkLockExecutor.FirewallRuleName(copy);
            var applied = blocker.Add(copy, ruleName);
            Assert(applied.Outcome == WfpBlockOutcome.Applied);
            var blocked = await RunWfpProbeProcessAsync(copy, port).ConfigureAwait(false);
            Assert(blocked.SocketErrorCode == SocketError.AccessDenied);
            Assert(blocker.Remove(copy));
            Assert((await RunWfpProbeProcessAsync(copy, port).ConfigureAwait(false)).ExitCode == 0);

            // 实测单接口双栈全协议阻断 + 4 条 IPv4 DHCP 68<->67 PERMIT 全部成功提交内核（12 条过滤器）
            var loopbackId = Guid.NewGuid();
            if (!blocker.AddInterfaceIsolation(loopbackId, loopbackLuid, 1, "Loopback"))
                throw new InvalidOperationException($"AddInterfaceIsolation failed: {blocker.LastError}");
            Assert(blocker.IsolatedInterfaces.Single().FilterIds.Count == 12
                && blocker.IsolatedInterfaces.Single().FilterIds.All(id => id != 0));
            var isolatedBlocked = await RunWfpProbeProcessAsync(copy, port).ConfigureAwait(false);
            Assert(isolatedBlocked.ExitCode != 0);
            Assert(blocker.RemoveInterfaceIsolation(loopbackId));
            Assert((await RunWfpProbeProcessAsync(copy, port).ConfigureAwait(false)).ExitCode == 0);

            // 验证进程阻断与句柄 Dispose 自动销毁
            Assert(blocker.Add(copy, ruleName).Outcome == WfpBlockOutcome.Applied);
            Assert(blocker.AddInterfaceIsolation(loopbackId, loopbackLuid, 1, "Loopback"));
            Assert(blocker.Remove(copy));
            // 解除最后一个进程阻断不得误拆有线接口隔离
            Assert(blocker.IsolatedInterfaces.Count == 1);
            Assert((await RunWfpProbeProcessAsync(copy, port).ConfigureAwait(false)).ExitCode != 0);
            blocker.Dispose();
            Assert((await RunWfpProbeProcessAsync(copy, port).ConfigureAwait(false)).ExitCode == 0);
        }
        finally
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try { if (File.Exists(copy)) File.Delete(copy); break; }
                catch { await Task.Delay(100).ConfigureAwait(false); }
            }
        }
    }

    private static async Task<(int ExitCode, SocketError? SocketErrorCode)> RunWfpProbeProcessAsync(string executable,
        int port)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            Arguments = $"--wfp-probe 127.0.0.1 {port}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        })!;
        var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        var parts = output.Trim().Split(':');
        return parts.Length == 3 && parts[0] == "SOCKET_ERROR"
            && int.TryParse(parts[1], out var code) && Enum.IsDefined(typeof(SocketError), code)
            ? (process.ExitCode, (SocketError?)code)
            : (process.ExitCode, null);
    }

    private static Task TestSettingsNavigation()
    {
        var model = CreateViewModel(new FakeViewModelCoordinator());
        Assert(!model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.SpecialNetwork);
        model.OpenSettings(SettingsSection.AutoHide);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.AutoHide);
        model.OpenOverview();
        Assert(!model.IsSettingsViewOpen);
        model.OpenSettings();
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.AutoHide);

        model.OpenOverview();
        model.OpenSettingsCommand.Execute(SettingsSection.PreemptiveLock);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.PreemptiveLock);
        model.SelectedSettingsSection = SettingsSection.GeneralGuard;
        model.OpenOverview();
        model.OpenSettingsCommand.Execute(null);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.GeneralGuard);
        model.OpenOverview();
        model.OpenLogsSettingsCommand.Execute(null);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.Logs);

        var requests = 0;
        model.BackToOverviewRequested += () => requests++;
        model.BackToOverviewCommand.Execute(null);
        Assert(requests == 1 && model.IsSettingsViewOpen && !model.HasPendingChanges);
        return Task.CompletedTask;
    }

    private static async Task TestSettingsSaveFailure()
    {
        var model = CreateViewModel(new FakeViewModelCoordinator());
        model.OpenSettings(SettingsSection.SoftwareUpdate);
        model.UpdateCustomMirrorPrefix = "invalid";
        await model.SaveCurrentConfigAsync();
        Assert(model.HasPendingChanges && model.UpdateCustomMirrorPrefix == "invalid");
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.SoftwareUpdate);
        model.DiscardPendingChanges();
        Assert(!model.HasPendingChanges && model.UpdateCustomMirrorPrefix == string.Empty);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.SoftwareUpdate);
    }

    private static Task TestDashboardSummaries()
    {
        var coordinator = new FakeViewModelCoordinator();
        var model = CreateViewModel(coordinator);
        model.ApplySnapshot(new GuardStateSnapshot
        {
            SpecialNetwork = new SpecialNetworkStatus
            {
                ActivePhysicalAdapters = [new PhysicalNetworkAdapterInfo { Name = "物理网卡" }]
            },
            Vpn = new VpnStatus
            {
                ActiveVpnAdapters = [new VirtualAdapterStatus { Name = "VPN 网卡" }],
                MatchedProcesses = [new DetectedProcessInfo { Pid = 1, ProcessName = "vpn" }]
            }
        });
        Assert(model.DiagnosticSummaryText == "高级诊断明细 · 物理网卡 1 / VPN 网卡 1 / 命中进程 1");
        Assert(model.PreemptiveLockSummary == "事前锁定：已开启");
        Assert(model.ConflictModeSummary == "事后兜底：自动关闭 VPN 并清理代理");

        coordinator.Config.PreemptiveLock.Enabled = false;
        coordinator.Config.ConflictMode = ConflictActionMode.AlertOnly;
        model.ApplySnapshot(GuardStateSnapshot.CreateInitial(string.Empty, string.Empty));
        Assert(model.PreemptiveLockSummary == "事前锁定：已关闭");
        Assert(model.ConflictModeSummary == "事后兜底：仅置顶强提醒");
        Assert(model.DiagnosticSummaryText == "高级诊断明细 · 物理网卡 0 / VPN 网卡 0 / 命中进程 0");
        return Task.CompletedTask;
    }

    private static Task TestSettingsDraftDiscard()
    {
        var coordinator = new FakeViewModelCoordinator();
        coordinator.Config.SpecialNetwork.Rules =
        [
            new SpecialNetworkRule { Id = "saved-rule", Name = "已保存网络", Enabled = true, Ssids = ["SavedWiFi"] }
        ];
        coordinator.Config.VpnDetection.ProcessRules =
        [
            new VpnProcessRule { Pattern = "savedvpn", DisplayName = "已保存 VPN", Enabled = true }
        ];
        coordinator.Config.AutoHide.CustomBlockRules =
        [
            new AutoHideAppRule { Pattern = "savedgame", DisplayName = "已保存游戏", Enabled = true }
        ];
        var model = CreateViewModel(coordinator);

        model.SpecialNetworkEnabled = false;
        model.SpecialNetworkRules.Single().Name = "草稿网络";
        model.PreemptiveLockEnabled = false;
        model.LockWifiEnabled = false;
        model.LockWiredEnabled = false;
        model.LockOnVpnStandby = true;
        model.LockVpnOutboundOnCampus = false;
        model.IsProcessPresenceMode = true;
        model.DetectSystemProxy = false;
        model.DetectVirtualAdapters = false;
        model.DetectProcesses = false;
        model.ProcessRules.Single().Pattern = "draftvpn";
        model.HideOnFullscreenOrGame = false;
        model.EnableCustomBlockList = false;
        model.FullscreenScope = FullscreenHideScope.SameScreenAsFloatingWindow;
        model.SilenceUrgentAlertsDuringAutoHide = true;
        model.AutoHideRules.Single().Pattern = "draftgame";
        model.ExcludedFullscreenProcessesText = "draft-exclusion";
        model.UpdateAutoCheckOnStartup = false;
        model.UpdateIncludePrerelease = true;
        model.UpdateDownloadRouteMode = UpdateDownloadRouteMode.OfficialOnly;
        model.UpdateCustomMirrorPrefix = "https://example.invalid/";
        model.IsAlertOnlyConflictMode = true;
        model.AddKnownVpnPrograms([Path.Combine(Path.GetTempPath(), "DraftVpn.exe")]);
        Assert(model.HasPendingChanges);

        model.FloatingVisible = false;
        coordinator.Config.FloatingWindow.IsVisible = false;
        model.FloatingLockedClickThrough = true;
        coordinator.Config.FloatingWindow.IsLockedClickThrough = true;
        model.FloatingMiniMascotMode = true;
        coordinator.Config.FloatingWindow.MiniMascotMode = true;
        model.MascotBubbleEnabled = false;
        coordinator.Config.FloatingWindow.MascotBubbleEnabled = false;

        model.DiscardPendingChanges();

        Assert(!model.HasPendingChanges);
        Assert(model.SpecialNetworkEnabled && model.SpecialNetworkRules.Single() is
            { Id: "saved-rule", Name: "已保存网络", SsidsText: "SavedWiFi" });
        Assert(model.PreemptiveLockEnabled && model.LockWifiEnabled && model.LockWiredEnabled
            && !model.LockOnVpnStandby && model.LockVpnOutboundOnCampus);
        Assert(model.IsTrafficTakeoverMode && model.DetectSystemProxy && model.DetectVirtualAdapters && model.DetectProcesses);
        Assert(model.ProcessRules.Single().Pattern == "savedvpn");
        Assert(model.HideOnFullscreenOrGame && model.EnableCustomBlockList
            && model.FullscreenScope == FullscreenHideScope.AnyScreen && !model.SilenceUrgentAlertsDuringAutoHide);
        Assert(model.AutoHideRules.Single().Pattern == "savedgame" && model.ExcludedFullscreenProcessesText == string.Empty);
        Assert(model.UpdateAutoCheckOnStartup && !model.UpdateIncludePrerelease
            && model.UpdateDownloadRouteMode == UpdateDownloadRouteMode.AutoMirrorFallback
            && model.UpdateCustomMirrorPrefix == string.Empty);
        Assert(model.IsAutoCloseConflictMode && !model.IsAlertOnlyConflictMode && model.KnownVpnPrograms.Count == 0);
        Assert(!model.FloatingVisible && model.FloatingLockedClickThrough && model.FloatingMiniMascotMode && !model.MascotBubbleEnabled);
        return Task.CompletedTask;
    }

    private static MainWindowViewModel CreateViewModel(FakeViewModelCoordinator coordinator) =>
        new(coordinator, () => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { });

    private static Task TestLegacyConfig()
    {
        var config = JsonSerializer.Deserialize<AppConfig>("""{"SchemaVersion":1,"SpecialNetwork":{"Rules":[]}}""",
            AppConfig.JsonOptions)!;
        config.Normalize();
        Assert(config.PreemptiveLock is { Enabled: true, LockWifiEnabled: true, LockWiredEnabled: true, LockOnVpnStandby: false });
        return Task.CompletedTask;
    }

    private static Task TestAutoHideConfigMigration()
    {
        var old = JsonSerializer.Deserialize<AppConfig>("""{"AutoHideOnFullscreen":false}""", AppConfig.JsonOptions)!;
        old.Normalize();
        Assert(old.SchemaVersion == 1 && !old.AutoHideOnFullscreen && !old.Clone().AutoHide.HideOnFullscreenOrGame);
        Assert(old.AutoHide is { HideOnFullscreenOrGame: false, EnableCustomBlockList: true,
            FullscreenScope: FullscreenHideScope.AnyScreen, SilenceUrgentAlertsDuringAutoHide: false });
        Assert(old.AutoHide.CustomBlockRules.Count == 0 && old.AutoHide.ExcludedFullscreenProcesses.Count == 0);

        var modern = JsonSerializer.Deserialize<AppConfig>("""
            {"AutoHide":{"HideOnFullscreenOrGame":true,"ExcludedFullscreenProcesses":[" obs.exe ","OBS"," "],
                         "CustomBlockRules":[{"Pattern":" "},{"Pattern":" Game* ","DisplayName":" 游戏 "} ]},
             "AutoHideOnFullscreen":false}
            """, AppConfig.JsonOptions)!;
        modern.Normalize();
        Assert(modern.AutoHide.HideOnFullscreenOrGame && modern.AutoHideOnFullscreen);
        Assert(modern.AutoHide.ExcludedFullscreenProcesses.SequenceEqual(["obs"]));
        Assert(modern.AutoHide.CustomBlockRules.Single() is
            { Pattern: "Game*", DisplayName: "游戏", Enabled: true, MatchMode: AutoHideAppMatchMode.WhenRunning });

        var reverse = JsonSerializer.Deserialize<AppConfig>(
            """{"AutoHideOnFullscreen":true,"AutoHide":{"HideOnFullscreenOrGame":false}}""", AppConfig.JsonOptions)!;
        reverse.Normalize();
        Assert(!reverse.AutoHide.HideOnFullscreenOrGame && !reverse.AutoHideOnFullscreen);
        return Task.CompletedTask;
    }

    private static Task TestAutoHideCustomRules()
    {
        var settings = new AutoHideSettings
        {
            HideOnFullscreenOrGame = false,
            CustomBlockRules =
            [
                new() { Pattern = "*", Enabled = false },
                new() { Pattern = " ObS?*.EXE ", DisplayName = "录屏软件" },
                new() { Pattern = "GENSHIN*.exe", MatchMode = AutoHideAppMatchMode.WhenForeground }
            ]
        };
        var environment = new AutoHideEnvironment(IsForegroundEligible: true, ForegroundProcessName: "explorer",
            RunningProcessNames: [" OBS64.exe ", "GenshinImpact"]);
        var running = AutoHideEvaluator.Evaluate(settings, environment);
        Assert(running is { IsHidden: true, IsFullscreenOrGame: false, MatchedApp: "录屏软件",
            ReasonText: "命中免打扰软件：录屏软件" });

        environment = environment with { RunningProcessNames = ["GenshinImpact", "obs"] };
        Assert(!AutoHideEvaluator.Evaluate(settings, environment).IsHidden);
        var foreground = environment with { ForegroundProcessName = " GenshinImpact.EXE " };
        Assert(AutoHideEvaluator.Evaluate(settings, foreground) is { IsHidden: true, MatchedApp: "GenshinImpact" });
        Assert(!AutoHideEvaluator.Evaluate(settings, foreground with { IsForegroundEligible = false }).IsHidden);
        Assert(!AutoHideEvaluator.Evaluate(settings, environment).IsHidden);
        settings.EnableCustomBlockList = false;
        Assert(!AutoHideEvaluator.Evaluate(settings, foreground).IsHidden);
        return Task.CompletedTask;
    }

    private static Task TestAutoHideFullscreenScope()
    {
        var settings = new AutoHideSettings { ExcludedFullscreenProcesses = [" OBS?.EXE "] };
        var environment = new AutoHideEnvironment(IsForegroundEligible: true, IsForegroundFullscreen: true,
            ForegroundProcessName: "obs1.exe", ForegroundTitle: "全屏预览", ForegroundMonitor: new IntPtr(1),
            FloatingWindowMonitor: new IntPtr(2));
        Assert(!AutoHideEvaluator.Evaluate(settings, environment).IsHidden);
        settings.CustomBlockRules.Add(new AutoHideAppRule { Pattern = "obs*", MatchMode = AutoHideAppMatchMode.WhenForeground });
        Assert(AutoHideEvaluator.Evaluate(settings, environment) is { IsHidden: true, IsFullscreenOrGame: false });
        settings.EnableCustomBlockList = false;
        settings.ExcludedFullscreenProcesses.Clear();
        Assert(AutoHideEvaluator.Evaluate(settings, environment) is { IsHidden: true, IsFullscreenOrGame: true, MatchedApp: "全屏预览" });

        settings.FullscreenScope = FullscreenHideScope.SameScreenAsFloatingWindow;
        Assert(!AutoHideEvaluator.Evaluate(settings, environment).IsHidden);
        var sameScreen = environment with { FloatingWindowMonitor = environment.ForegroundMonitor };
        Assert(AutoHideEvaluator.Evaluate(settings, sameScreen).IsFullscreenOrGame);
        Assert(AutoHideEvaluator.Evaluate(settings, sameScreen with
        {
            IsForegroundFullscreen = false, NotificationState = FullscreenNotificationState.Busy
        }).IsFullscreenOrGame);
        var unknownScreen = new AutoHideEnvironment(FloatingWindowMonitor: new IntPtr(1));
        Assert(!AutoHideEvaluator.Evaluate(settings, unknownScreen with { NotificationState = FullscreenNotificationState.Busy }).IsHidden);
        Assert(AutoHideEvaluator.Evaluate(settings, unknownScreen with { NotificationState = FullscreenNotificationState.RunningD3DFullscreen })
            is { IsHidden: true, ReasonText: "检测到全屏应用或游戏" });
        Assert(AutoHideEvaluator.Evaluate(settings, unknownScreen with { NotificationState = FullscreenNotificationState.PresentationMode }).IsHidden);
        return Task.CompletedTask;
    }

    private static Task TestAutoHideUrgentVisibility()
    {
        foreach (bool userVisible in new[] { false, true })
        {
            Assert(AutoHideEvaluator.ShouldShowFloatingWindow(userVisible, true, true, false));
            Assert(!AutoHideEvaluator.ShouldShowFloatingWindow(userVisible, true, true, true));
            Assert(AutoHideEvaluator.ShouldShowFloatingWindow(userVisible, false, true, true));
            Assert(!AutoHideEvaluator.ShouldShowFloatingWindow(userVisible, true, false, false));
            Assert(AutoHideEvaluator.ShouldShowFloatingWindow(userVisible, false, false, false) == userVisible);
        }
        return Task.CompletedTask;
    }

    private static Task TestMascotStickerPool()
    {
        Assert(MascotStickerPool.Stickers.Count == 6);
        Assert(MascotStickerPool.Stickers.All(x => !x.ToString().Contains("guard_blocked", StringComparison.Ordinal)
            && !x.ToString().Contains("guard_paused", StringComparison.Ordinal)));
        var pool = new MascotStickerPool(new Random(17));
        var drawn = new List<Uri>();
        for (int i = 0; i < 50; i++) drawn.Add(pool.Next());
        Assert(drawn.Zip(drawn.Skip(1), (a, b) => a != b).All(x => x));
        Assert(MascotStickerPool.Stickers.All(drawn.Contains));
        return Task.CompletedTask;
    }

    private static Task TestSimplifiedWiredSettingsUi()
    {
        var id1 = Guid.NewGuid().ToString("D");
        var id2 = Guid.NewGuid().ToString("D");
        var coordinator = new FakeViewModelCoordinator();
        var model = CreateViewModel(coordinator);
        Assert(!model.HasMultipleWiredAdapters && model.WiredAutoDetectSummary.Contains("未检测到", StringComparison.Ordinal));
        Assert(model.ManualWiredIsolationButtonText == "一键隔离有线网");

        coordinator.WiredAdapters = [new WiredAdapterCandidate(id1, "以太网", "Realtek PCIe", "已连接", true, false, true)];
        Assert(!model.HasMultipleWiredAdapters && model.WiredAutoDetectSummary.Contains("以太网", StringComparison.Ordinal));

        coordinator.WiredAdapters =
        [
            new WiredAdapterCandidate(id1, "以太网", "Realtek PCIe", "已连接", true, false, true),
            new WiredAdapterCandidate(id2, "以太网 2", "USB GbE", "未插线", false, false, true)
        ];
        Assert(model.HasMultipleWiredAdapters && model.WiredAdapterOptions.Count == 3);
        Assert(model.WiredAdapterOptions[0].Value == string.Empty && model.WiredAdapterOptions[1].Value == id1);
        Assert(model.SelectedWiredAdapterId == string.Empty);

        model.SelectedWiredAdapterId = id2;
        Assert(model.HasPendingChanges && model.SelectedWiredAdapterId == id2);
        model.DiscardPendingChanges();
        Assert(!model.HasPendingChanges && model.SelectedWiredAdapterId == string.Empty);

        coordinator.CurrentSnapshot = GuardStateSnapshot.CreateInitial(string.Empty, string.Empty) with
        {
            PreemptiveLock = new PreemptiveLockStatus
            {
                IsolatedWiredAdapters = [new IsolatedWiredAdapterInfo(id1, "以太网", "Realtek", 3, true, DateTimeOffset.Now)],
                IsManualWiredIsolationActive = true
            }
        };
        Assert(model.ManualWiredIsolationButtonText == "恢复有线网通行");
        return Task.CompletedTask;
    }

    private static Task TestMascotPresentation()
    {
        var expected = new (MascotVisualState State, MascotBubbleTone Tone, string? Auto, string Hover, string[] Pokes)[]
        {
            (MascotVisualState.CampusProtected, MascotBubbleTone.Safe, "连上校园网啦，本鱼帮你安心看着，咕噜~", "校园网受保护 · 没开 VPN", ["校园网稳稳的，本鱼在站岗呢~", "咕噜~ 放心用校园网，有鱼守着！"]),
            (MascotVisualState.PreemptiveLocked, MascotBubbleTone.Locked, "校园网门锁死啦，安心用 VPN 吧，咕噜~", "校园网已提前上锁 · VPN 安全运行中", ["校园网门本鱼锁得死死的，VPN 随便用~", "放心游吧，不会偷偷连回校园网的，咕噜！"]),
            (MascotVisualState.WiredSoftIsolated, MascotBubbleTone.Locked, "有线校园网已软隔离，网页登录不断线，放心走热点用 VPN 吧，咕噜~", "有线网已软隔离 · 热点分流保护中", ["网线不用拔，本鱼已经把流量稳稳切到热点啦~", "有线校园网稳稳保着网页登录，安心用热点吧，咕噜！"]),
            (MascotVisualState.AutoHandling, MascotBubbleTone.Alert, "抓到冲突啦！本鱼正在火速拔线处理…", "发现冲突 · 本鱼正在处理中", ["别急别急，本鱼正在帮你把冲突按下去…"]),
            (MascotVisualState.AutoResolved, MascotBubbleTone.Safe, "搞定！本鱼刚把冲突的 VPN 关掉啦，咕噜~", "刚自动处理完一次冲突", ["刚才差点撞车，已经被本鱼安全拦下啦！"]),
            (MascotVisualState.ConflictAlert, MascotBubbleTone.Alert, "校园网和 VPN 撞车啦！快点本鱼处理！", "发现网络冲突 · 快点本鱼处理", ["两边同时开着呢，快点本鱼关掉 VPN 或先暂停！"]),
            (MascotVisualState.EscalatedAlert, MascotBubbleTone.Alert, "本鱼按不住这个 VPN 啦，快手动点一下！", "自动处理受阻 · 请手动处理", ["它一直在复活，鱼鳍按不住啦，快手动关一下！"]),
            (MascotVisualState.Paused, MascotBubbleTone.Paused, "本鱼先摸会儿鱼，有事随时叫我，咕噜~", "本鱼摸鱼暂停中", ["本鱼摸鱼休息中，需要时再叫我~"]),
            (MascotVisualState.Idle, MascotBubbleTone.Safe, null, "本鱼安静值班中 · 当前无冲突", ["咕噜~ 一切正常，本鱼在角落安静呆着呢", "风平浪静，有情况本鱼再喊你~"]),
            (MascotVisualState.VpnNoConflict, MascotBubbleTone.Safe, null, "VPN 运行中 · 本鱼盯着呢，没冲突", ["VPN 开着呢，本鱼帮你盯紧啦，目前没冲突"])
        };
        foreach (var item in expected)
        {
            var actual = MascotPresentationPolicy.Get(item.State);
            Assert(actual.Tone == item.Tone && actual.Automatic == item.Auto && actual.Hover == item.Hover && actual.Poke.SequenceEqual(item.Pokes));
        }
        var timed = MascotPresentationPolicy.Get(MascotVisualState.Paused, "03:09");
        Assert(timed.Hover == "摸鱼暂停中 · 还剩 03:09" && timed.Poke.Contains("摸鱼休息中，还剩 03:09 继续站岗~"));
        Assert(MascotPresentationPolicy.FrequentPokes.SequenceEqual(["别戳鱼肚皮啦，本鱼一直在认真看网呢！", "再戳本鱼就要翻身躺平吐泡泡啦，咕噜~"]));
        Assert(MascotPresentationPolicy.Resolve(true, true, true, true, true, true, true, true) == MascotVisualState.Paused);
        Assert(MascotPresentationPolicy.Resolve(false, true, true, true, true, true, true, true) == MascotVisualState.EscalatedAlert);
        Assert(MascotPresentationPolicy.Resolve(false, false, false, false, false, true, false, true, false, true) == MascotVisualState.WiredSoftIsolated);
        return Task.CompletedTask;
    }

    private static Task TestRepresentativeFrame()
    {
        LightweightGifImage.FrameMetrics M(double opaque, double nonDark) => new(opaque, nonDark);
        var metrics = new[] { M(1, 0), M(.9, .006), M(0, 0), M(.2, .02), M(1, 1), M(.4, .36) };
        Assert(LightweightGifImage.SelectRepresentativeFrame(metrics) == 5);
        Assert(LightweightGifImage.SelectRepresentativeFrame([M(1, 0), M(.5, .02)]) == 0);
        return Task.CompletedTask;
    }

    private static Task TestMascotBubbleFallback()
    {
        Assert(!MascotPresentationPolicy.ShouldAutoBubble(MascotVisualState.CampusProtected, false));
        Assert(!MascotPresentationPolicy.ShouldAutoBubble(MascotVisualState.VpnNoConflict, false));
        Assert(!MascotPresentationPolicy.ShouldAutoBubble(MascotVisualState.WiredSoftIsolated, false));
        Assert(MascotPresentationPolicy.ShouldAutoBubble(MascotVisualState.WiredSoftIsolated, true));
        foreach (var urgent in new[] { MascotVisualState.ConflictAlert, MascotVisualState.EscalatedAlert, MascotVisualState.AutoHandling })
            Assert(MascotPresentationPolicy.ShouldAutoBubble(urgent, false));
        Assert(!MascotPresentationPolicy.ShouldBubbleOnTransition(MascotVisualState.CampusProtected, MascotVisualState.CampusProtected, 4, 4, true));
        Assert(MascotPresentationPolicy.ShouldBubbleOnTransition(MascotVisualState.CampusProtected, MascotVisualState.CampusProtected, 4, 5, true));
        return Task.CompletedTask;
    }

    private static Task TestOnboardingPolicy()
    {
        var legacy = JsonSerializer.Deserialize<AppConfig>("""{"SchemaVersion":1,"SpecialNetwork":{"Rules":[]}}""", AppConfig.JsonOptions)!;
        Assert(!legacy.HasCompletedOnboarding);
        var fresh = AppConfig.CreateDefault();
        Assert(OnboardingPolicy.ShouldAutoShowOnboarding(fresh, false));
        foreach (var set in new Action<SpecialNetworkRule>[]
        {
            r => r.Ssids.Add("Campus"), r => r.CidrSubnets.Add("10.0.0.0/8"),
            r => r.DefaultGateways.Add("10.0.0.1"), r => r.DnsSuffixes.Add("school.edu"),
            r => r.IntranetProbeTarget = "https://school.edu"
        })
        {
            var configured = AppConfig.CreateDefault(); set(configured.SpecialNetwork.Rules[0]);
            Assert(!OnboardingPolicy.ShouldAutoShowOnboarding(configured, false));
        }
        var complete = AppConfig.CreateDefault(); complete.HasCompletedOnboarding = true;
        Assert(!OnboardingPolicy.ShouldAutoShowOnboarding(complete, false));
        Assert(!OnboardingPolicy.ShouldAutoShowOnboarding(AppConfig.CreateDefault(), true));
        var disabled = AppConfig.CreateDefault(); disabled.SpecialNetwork.Rules[0].Enabled = false;
        Assert(!OnboardingPolicy.HasValidSpecialNetworkRule(disabled));
        var blank = AppConfig.CreateDefault(); blank.SpecialNetwork.Rules[0].Ssids = [" "]; blank.SpecialNetwork.Rules[0].CidrSubnets = ["\t"];
        Assert(!OnboardingPolicy.HasValidSpecialNetworkRule(blank));
        return Task.CompletedTask;
    }

    private static Task TestLedgerScript()
    {
        var root = Temp();
        var paths = new AppPaths(root, root);
        var store = new NetworkLockLedgerStore(paths);
        var adapter = new LockedWiredAdapterInfo(Guid.NewGuid().ToString("D"), "以太网 2", "Intel 100%", WiredLockReason.PreemptiveWiredIdle, DateTimeOffset.Now);
        var isolation = new WiredIsolationLockEntry(Guid.NewGuid().ToString("D"), "以太网", "Realtek", 12, 0x0006000000000001UL,
            true, true, 5, true, false, 25, false, DateTimeOffset.Now, true);
        var ledger = new NetworkLockLedger([new WifiLockEntry("Campus WiFi 100%")], [new WiredLockEntry(adapter)], null, [isolation]);
        store.SaveLedger(ledger);
        store.SaveScript(ledger);
        var bytes = File.ReadAllBytes(paths.EmergencyNetworkUnlockScriptPath);
        Assert(bytes.Length > 3 && !(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF));
        var script = Encoding.UTF8.GetString(bytes);
        Assert(script.StartsWith("@echo off\r\nchcp 65001 >nul\r\n", StringComparison.Ordinal));
        Assert(script.Contains("以太网 2", StringComparison.Ordinal) && script.Contains("Campus WiFi 100%%", StringComparison.Ordinal));
        Assert(script.Contains("interface ipv4 set interface interface=12 metric=automatic", StringComparison.Ordinal));
        Assert(script.Contains("interface ipv6 set interface interface=12 metric=25", StringComparison.Ordinal));
        Assert(script.Contains("ipconfig.exe\" /flushdns", StringComparison.Ordinal));
        Assert(store.Load().WiredIsolationEntries.Single().V6Metric == 25);
        store.SaveLedger(NetworkLockLedger.Empty); store.SaveScript(NetworkLockLedger.Empty);
        Assert(!File.ReadAllText(paths.EmergencyNetworkUnlockScriptPath).Contains("Campus WiFi", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static async Task TestWriteAheadFailureHandling()
    {
        var (service, paths, config, fake, _) = CreateWithWfp();
        var store = new NetworkLockLedgerStore(paths);
        config.SpecialNetwork.Rules = [new() { Enabled = true, Ssids = ["Campus-Fail", "Campus-Ok"] }];

        // 加锁失败时：执行前先落盘，失败后应回滚账本
        bool sawLedgerDuringLock = false;
        fake.WifiHook = (ssid, blocked) =>
        {
            if (blocked && ssid == "Campus-Fail")
            {
                sawLedgerDuringLock = store.Load().Wifi.Any(e => e.Ssid == "Campus-Fail");
                return new LockCommandResult(LockCommandOutcome.Failed, "mock fail");
            }
            if (!blocked && ssid == "Campus-Ok")
                return new LockCommandResult(LockCommandOutcome.Failed, "mock unlock fail");
            return LockCommandResult.Ok;
        };

        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [], false, CancellationToken.None);
        Assert(sawLedgerDuringLock);
        var afterLock = store.Load();
        Assert(!afterLock.Wifi.Any(e => e.Ssid == "Campus-Fail"));
        Assert(afterLock.Wifi.Any(e => e.Ssid == "Campus-Ok" && e.Applied));

        // 解锁失败时：账本必须保留该项，确保下次或离线脚本仍可恢复
        await service.ReconcileAsync(config, VpnDetectionState.Off, false, [], false, CancellationToken.None);
        var afterFailedUnlock = store.Load();
        Assert(afterFailedUnlock.Wifi.Any(e => e.Ssid == "Campus-Ok"));
        Assert(File.ReadAllText(paths.EmergencyNetworkUnlockScriptPath).Contains("Campus-Ok", StringComparison.Ordinal));
    }

    private static async Task TestCrashRecoverySelfHeal()
    {
        // 1) 上次老版本异常崩溃遗留 admin=disabled 网卡 + Wi-Fi 账本 -> 升级首启自动恢复 admin=enabled 并清空账本
        var root1 = Temp();
        var paths1 = new AppPaths(root1, root1);
        var store1 = new NetworkLockLedgerStore(paths1);
        var id1 = Guid.NewGuid();
        store1.SaveLedger(new NetworkLockLedger(
            [new WifiLockEntry("Campus-Crash", Applied: true)],
            [new WiredLockEntry(new LockedWiredAdapterInfo(id1.ToString("D"), "以太网", "Real", WiredLockReason.PreemptiveWiredIdle, DateTimeOffset.Now), Applied: true)]));
        var fake1 = new FakeExecutor();
        using var svc1 = new PreemptiveNetworkLockService(store1, fake1, new GuardLogger(paths1), new FakeWfp());
        await svc1.ReconcileAsync(AppConfig.CreateDefault(), VpnDetectionState.Off, false, [], false, CancellationToken.None);
        Assert(fake1.Wifi.Any(x => x.Ssid == "Campus-Crash" && !x.Blocked));
        Assert(fake1.Wired.Any(x => x.Id == id1 && x.Enabled));
        Assert(!store1.Load().HasEntries);
        Assert(!File.ReadAllText(paths1.EmergencyNetworkUnlockScriptPath).Contains("Campus-Crash", StringComparison.Ordinal));

        // 2) 重启时账本存在软隔离记录（原跃点 25），且当前仍满足隔离条件 -> 重新下发 WFP 且绝不把当前 9999 覆盖原跃点 25
        var root2 = Temp();
        var paths2 = new AppPaths(root2, root2);
        var store2 = new NetworkLockLedgerStore(paths2);
        var id2 = Guid.NewGuid();
        store2.SaveLedger(new NetworkLockLedger(
            [new WifiLockEntry("Campus-Keep", Applied: true), new WifiLockEntry("Campus-Stale", Applied: true)],
            [],
            null,
            [new WiredIsolationLockEntry(id2.ToString("D"), "以太网", "Real", 7, 0x1002UL, true, false, 25, true, true, 0, false, DateTimeOffset.Now, Applied: true)]));
        var fake2 = new FakeExecutor { CurrentMetric = (true, false, 9999, true, false, 9999) };
        var wfp2 = new FakeWfp();
        using var svc2 = new PreemptiveNetworkLockService(store2, fake2, new GuardLogger(paths2), wfp2);
        var cfg2 = AppConfig.CreateDefault();
        cfg2.SpecialNetwork.Rules = [new() { Enabled = true, Ssids = ["Campus-Keep"] }];
        var row2 = Wired(id2, true, true, 0x1002UL, 7);
        await svc2.ReconcileAsync(cfg2, VpnDetectionState.Active, false, [row2], hasNonCampusWifi: true, CancellationToken.None);
        Assert(fake2.Wifi.Any(x => x.Ssid == "Campus-Stale" && !x.Blocked));
        Assert(!fake2.Wifi.Any(x => x.Ssid == "Campus-Keep" && !x.Blocked));
        Assert(wfp2.IsolatedInterfaces.Any(i => i.AdapterId == id2));
        Assert(store2.Load().WiredIsolationEntries.Single().V4Metric == 25);
        // 离网/关 VPN 时必须还原原跃点 25 而非 9999
        await svc2.ReconcileAsync(cfg2, VpnDetectionState.Off, false, [row2], hasNonCampusWifi: true, CancellationToken.None);
        Assert(fake2.MetricCalls[^1] is { V4Auto: false, V4Metric: 25, V6Auto: true });
        Assert(!store2.Load().HasEntries);
    }

    private static async Task TestGracefulStopUnlock()
    {
        var (service, paths, config, fake, wfp) = CreateWithWfp();
        var id = Guid.NewGuid();
        config.SpecialNetwork.Rules = [new() { Enabled = true, Ssids = ["Campus-Exit"] }];
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [Wired(id, false, false)], false, CancellationToken.None);
        Assert(new NetworkLockLedgerStore(paths).Load().HasEntries && wfp.IsolatedInterfaces.Count == 1);

        var stopResult = await service.StopAsync(CancellationToken.None);
        Assert(stopResult.Success);
        Assert(fake.Wifi.Any(x => x.Ssid == "Campus-Exit" && !x.Blocked));
        Assert(wfp.IsolatedInterfaces.Count == 0 && fake.MetricCalls.Any(m => m.V4Auto));
        Assert(!new NetworkLockLedgerStore(paths).Load().HasEntries);
    }

    private static async Task TestWifiFiltering()
    {
        var (service, _, config, fake, _) = CreateWithWfp();
        config.SpecialNetwork.Rules =
        [
            new() { Enabled = true, Ssids = [" Campus ", "Campus", "Campus-*", "Campus?"] },
            new() { Enabled = false, Ssids = ["Disabled"] }
        ];
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [], false, CancellationToken.None);
        Assert(fake.Wifi.Count(x => x.Blocked && x.Ssid == "Campus") == 1);
        Assert(!fake.Wifi.Any(x => x.Ssid == "Disabled"));
        var status = service.GetStatus(config, VpnDetectionState.Active, false);
        Assert(status.SkippedWildcardSsids.Count == 2);
    }

    private static async Task TestWiredSoftIsolationMetricAndRollback()
    {
        var proxyRestores = 0;
        var root = Temp();
        var paths = new AppPaths(root, root);
        var store = new NetworkLockLedgerStore(paths);
        var fake = new FakeExecutor { CurrentMetric = (true, false, 35, true, true, 0) };
        var wfp = new FakeWfp();
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        using var service = new PreemptiveNetworkLockService(store, fake, new GuardLogger(paths), wfp, () => proxyRestores++, () => now);
        var config = AppConfig.CreateDefault();
        var id = Guid.NewGuid();
        var idle = Wired(id, false, false, 0x2001UL, 9);

        // 1) 跃点修改失败时：必须完整回滚 WFP、还原原跃点并清理账本；且冷却期内不再 200ms 循环重试刷屏
        fake.MetricHook = (_, v4Metric) => v4Metric == 9999 ? new LockCommandResult(LockCommandOutcome.Failed, "mock metric fail") : LockCommandResult.Ok;
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [idle], false, CancellationToken.None);
        Assert(wfp.IsolatedInterfaces.Count == 0 && !store.Load().HasEntries);
        Assert(fake.MetricCalls.Last() is { V4Auto: false, V4Metric: 35, V6Auto: true });
        var callsAfterFirstFail = fake.MetricCalls.Count;

        // 冷却期内（+2 秒）再次自动巡检必须跳过，防止改跃点触发系统事件导致死循环
        now = now.AddSeconds(2);
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [idle], false, CancellationToken.None);
        Assert(fake.MetricCalls.Count == callsAfterFirstFail);

        // 2) 超过冷却期（+4 秒，共 6 秒 > 5 秒）后自动重试：正常施加软隔离（写账本 + 下发 WFP + 设跃点 9999 + 刷 DNS）
        now = now.AddSeconds(4);
        fake.MetricHook = null;
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [idle], false, CancellationToken.None);
        Assert(wfp.IsolatedInterfaces.Count == 1 && fake.FlushDnsCount >= 1);
        Assert(fake.MetricCalls.Last() is { V4Auto: false, V4Metric: 9999, V6Auto: false, V6Metric: 9999 });
        Assert(store.Load().WiredIsolationEntries.Single() is { Applied: true, V4Metric: 35, V6AutomaticMetric: true });

        // 3) 退出 VPN 解除软隔离：移 WFP + 还原原跃点 35 / Auto + 刷 DNS + VPN 未开启时恢复系统代理
        var flushesBefore = fake.FlushDnsCount;
        await service.ReconcileAsync(config, VpnDetectionState.Off, false, [idle], false, CancellationToken.None);
        Assert(wfp.IsolatedInterfaces.Count == 0 && !store.Load().HasEntries);
        Assert(fake.MetricCalls.Last() is { V4Auto: false, V4Metric: 35, V6Auto: true });
        Assert(fake.FlushDnsCount > flushesBefore && proxyRestores == 1);

        // 4) 失败冷却期间用户手动点击「一键隔离有线网」必须立即清冷却并生效
        fake.MetricHook = (_, v4Metric) => v4Metric == 9999 ? new LockCommandResult(LockCommandOutcome.Failed, "mock fail 2") : LockCommandResult.Ok;
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [idle], false, CancellationToken.None);
        Assert(wfp.IsolatedInterfaces.Count == 0);
        fake.MetricHook = null;
        var manualRes = await service.SetManualWiredIsolationAsync(config, [idle], true, VpnDetectionState.Active, CancellationToken.None);
        Assert(manualRes.Success && wfp.IsolatedInterfaces.Count == 1);
        await service.SetManualWiredIsolationAsync(config, [idle], false, VpnDetectionState.Off, CancellationToken.None);
        Assert(wfp.IsolatedInterfaces.Count == 0);
    }

    private static async Task TestDualNetworkHotspotSplitAndConflictCoordination()
    {
        var (service, paths, config, fake, wfp) = CreateWithWfp();
        var wiredId = Guid.NewGuid();
        var wifiId = Guid.NewGuid();
        var vpnExe = Path.Combine(paths.DataDirectory, "MyVpn.exe");
        config.PreemptiveLock.KnownVpnExecutablePaths = [vpnExe];
        var activeWired = Wired(wiredId, true, true, 0x3001UL, 11);

        // 场景 1：双网（有线校园网 + 非校园网手机热点）开 VPN -> 自动软隔离有线口，effectiveCampusConnected = false（不锁 VPN 进程，不判定冲突）
        var dualNetwork = new SpecialNetworkStatus
        {
            IsConnected = true,
            MatchedAdapterIds = [wiredId.ToString("D")],
            ActivePhysicalAdapters =
            [
                new PhysicalNetworkAdapterInfo { Id = wiredId.ToString("D"), Name = "以太网", InterfaceType = "Ethernet", IPv4Addresses = ["10.10.1.2"] },
                new PhysicalNetworkAdapterInfo { Id = wifiId.ToString("D"), Name = "WLAN", InterfaceType = "Wireless80211", SsidOrProfileName = "PhoneHotspot", IPv4Addresses = ["172.20.10.2"] }
            ]
        };
        Assert(SpecialNetworkDetector.HasNonCampusWifi(dualNetwork));
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [activeWired], true, CancellationToken.None);
        var isolated = service.GetActiveIsolatedWiredIds();
        Assert(isolated.Contains(wiredId));
        var effectiveCampus = dualNetwork.IsConnected && !(dualNetwork.MatchedAdapterIds.Count > 0 && dualNetwork.MatchedAdapterIds.All(id => isolated.Contains(Guid.Parse(id))));
        Assert(!effectiveCampus);
        await service.ReconcileFirewallAsync(config, effectiveCampus, false, CancellationToken.None);
        Assert(wfp.Entries.Count == 0);

        // 场景 2：单网（仅有线校园网、无热点）开 VPN -> 不软隔离有线口，严格下发 VPN 进程 WFP 阻断并触发冲突判定
        await service.ReconcileAsync(config, VpnDetectionState.Off, false, [activeWired], false, CancellationToken.None);
        var singleCampus = new SpecialNetworkStatus
        {
            IsConnected = true,
            MatchedAdapterIds = [wiredId.ToString("D")],
            ActivePhysicalAdapters = [new PhysicalNetworkAdapterInfo { Id = wiredId.ToString("D"), Name = "以太网", InterfaceType = "Ethernet", IPv4Addresses = ["10.10.1.2"] }]
        };
        Assert(!SpecialNetworkDetector.HasNonCampusWifi(singleCampus));
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [activeWired], false, CancellationToken.None);
        Assert(service.GetActiveIsolatedWiredIds().Count == 0);
        await service.ReconcileFirewallAsync(config, true, false, CancellationToken.None);
        Assert(wfp.Entries.Count == 1);
        await service.ReconcileFirewallAsync(config, false, false, CancellationToken.None);

        // 场景 3：仅普通家用有线网（非校园网、未连 Wi-Fi）开 VPN -> 不误隔离家用网线
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [activeWired], false, CancellationToken.None);
        Assert(service.GetActiveIsolatedWiredIds().Count == 0 && wfp.IsolatedInterfaces.Count == 0);

        // 场景 4：手动「一键隔离有线网 / 恢复有线网」切换，且一键全解锁重置手动状态
        var manualOn = await service.SetManualWiredIsolationAsync(config, [activeWired], true, VpnDetectionState.Off, CancellationToken.None);
        Assert(manualOn.Success && service.GetActiveIsolatedWiredIds().Contains(wiredId));
        Assert(service.GetStatus(config, VpnDetectionState.Off, false).IsManualWiredIsolationActive);
        var manualOff = await service.SetManualWiredIsolationAsync(config, [activeWired], false, VpnDetectionState.Off, CancellationToken.None);
        Assert(manualOff.Success && service.GetActiveIsolatedWiredIds().Count == 0);
        Assert((await service.SetManualWiredIsolationAsync(config, [activeWired], true, VpnDetectionState.Off, CancellationToken.None)).Success);
        Assert((await service.UnlockAllAsync(config.PreemptiveLock, VpnDetectionState.Off, CancellationToken.None)).Success);
        Assert(!service.GetStatus(config, VpnDetectionState.Off, false).IsManualWiredIsolationActive && wfp.IsolatedInterfaces.Count == 0);
        Assert(fake.FlushDnsCount > 0);
    }

    private static async Task TestManualSuppression()
    {
        var (service, _, config, _, wfp) = CreateWithWfp();
        var id = Guid.NewGuid();
        var down = Wired(id, false, false);
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [down], false, CancellationToken.None);
        Assert(wfp.IsolatedInterfaces.Count == 1);
        await service.UnlockAllAsync(config.PreemptiveLock, VpnDetectionState.Active, CancellationToken.None);
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [down], false, CancellationToken.None);
        Assert(wfp.IsolatedInterfaces.Count == 0);
        await service.ReconcileAsync(config, VpnDetectionState.Off, false, [down], false, CancellationToken.None);
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [down], false, CancellationToken.None);
        Assert(wfp.IsolatedInterfaces.Count == 1);
    }

    private static async Task TestStandbyAndCoordinatorMonitorLifetime()
    {
        // 1) LockOnVpnStandby false vs true
        var (service, _, config, fake, _) = CreateWithWfp();
        config.SpecialNetwork.Rules = [new() { Enabled = true, Ssids = ["Campus-Standby"] }];
        config.PreemptiveLock.LockOnVpnStandby = false;
        await service.ReconcileAsync(config, VpnDetectionState.Standby, false, [], false, CancellationToken.None);
        Assert(fake.Wifi.Count == 0);
        config.PreemptiveLock.LockOnVpnStandby = true;
        await service.ReconcileAsync(config, VpnDetectionState.Standby, false, [], false, CancellationToken.None);
        Assert(fake.Wifi.Any(x => x.Ssid == "Campus-Standby" && x.Blocked));

        // 2) GuardCoordinator: StartAsync -> ForceScanNowAsync 后 WiredLinkMonitor 不得被误释放，StopAsync 后必须释放
        var root = Temp();
        var paths = new AppPaths(root, root);
        var store = new ConfigStore(paths);
        var cfg = AppConfig.CreateDefault();
        cfg.KeepAliveWatchdogEnabled = false;
        cfg.SpecialNetwork.Enabled = false;
        store.Save(cfg);
        using var coordinator = new GuardCoordinator(store, new GuardLogger(paths), null, new FakeExecutor(),
            (_, _, _) => new VpnDetector.Detection(new VpnStatus { State = VpnDetectionState.Off }, []));
        await coordinator.StartAsync();
        var sessionField = typeof(GuardCoordinator).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var session = sessionField.GetValue(coordinator)!;
        var monitorField = session.GetType().GetField("WiredLinkMonitor", BindingFlags.Instance | BindingFlags.Public)!;
        var monitorBefore = monitorField.GetValue(session);
        await coordinator.ForceScanNowAsync();
        var monitorAfterScan = monitorField.GetValue(session);
        Assert(ReferenceEquals(monitorBefore, monitorAfterScan));
        if (monitorBefore is not null)
        {
            var handleField = monitorBefore.GetType().GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert((IntPtr)handleField.GetValue(monitorBefore)! != IntPtr.Zero);
        }
        await coordinator.StopAsync();
        Assert(monitorField.GetValue(session) is null);
    }

    private static Task TestAppVersionInfo()
    {
        Assert(AppVersionInfo.CurrentVersion == "1.3.5");
        Assert(AppVersionInfo.DisplayVersion == "v1.3.5");
        Assert(AppVersionInfo.FormatDisplayVersion("1.2.3") == "v1.2.3");
        Assert(AppVersionInfo.FormatDisplayVersion("v1.2.3-beta.1+abcdef") == "v1.2.3-beta.1");
        Assert(AppVersionInfo.FormatDisplayVersion("  ") == "v0.0.0");
        return Task.CompletedTask;
    }

    private static Task TestFirewallLegacyFiles()
    {
        var (_, paths, _, _) = Create();
        Directory.CreateDirectory(paths.DataDirectory);
        File.WriteAllText(paths.ConfigFilePath, """{"SchemaVersion":1,"PreemptiveLock":{"Enabled":true}}""");
        File.WriteAllText(paths.NetworkLockLedgerPath, """{"Wifi":[{"Ssid":"Campus","Applied":true}],"Wired":[]}""");
        var config = new ConfigStore(paths).Load(new GuardLogger(paths));
        var ledger = new NetworkLockLedgerStore(paths).Load();
        Assert(config.SchemaVersion == 1 && config.PreemptiveLock.LockVpnOutboundOnCampus);
        Assert(config.PreemptiveLock.KnownVpnExecutablePaths.Count == 0);
        Assert(ledger.HasEntries && ledger.Wifi.Single().Ssid == "Campus" && ledger.FirewallEntries.Length == 0);
        return Task.CompletedTask;
    }

    private static async Task TestLegacyFirewallCleanup()
    {
        var (service, paths, config, fake, wfp) = CreateWithWfp();
        var vpn = Path.Combine(paths.DataDirectory, "VPN.exe");
        var name = NetshNetworkLockExecutor.FirewallRuleName(vpn);
        var store = new NetworkLockLedgerStore(paths);
        store.SaveLedger(new NetworkLockLedger([], [], [new FirewallLockEntry(name, vpn, true)]));
        Assert(store.Load().FirewallEntries.Length == 1);

        // 首次巡检即静默清理一次旧版 netsh 规则，并同步清除账本与急救脚本。
        await service.ReconcileFirewallAsync(config, false, false, CancellationToken.None);
        Assert(fake.Firewall.SequenceEqual([(name, vpn, false)]));
        Assert(!store.Load().HasEntries && wfp.Entries.Count == 0);
        Assert(!File.ReadAllText(paths.EmergencyNetworkUnlockScriptPath).Contains(name, StringComparison.Ordinal));
        await service.ReconcileFirewallAsync(config, false, false, CancellationToken.None);
        Assert(fake.Firewall.Count == 1);
    }

    private static async Task TestFirewallReconcile()
    {
        var (service, paths, config, fake, wfp) = CreateWithWfp();
        var root = paths.DataDirectory;
        var vpn = Path.Combine(root, "示例 VPN.exe");
        var updated = Path.Combine(root, "另一个 VPN.exe");
        var missing = Path.Combine(root, "已卸载 VPN.exe");
        wfp.Missing.Add(missing);
        config.PreemptiveLock.KnownVpnExecutablePaths = [missing, vpn, vpn.ToUpperInvariant()];
        var token = CancellationToken.None;
        var ledger = new NetworkLockLedgerStore(paths);
        await service.ReconcileFirewallAsync(config, true, true, token);
        Assert(wfp.Entries.Count == 0);
        await service.ReconcileFirewallAsync(config, true, false, token, () => false);
        Assert(wfp.Entries.Count == 0);

        // 缺失路径安全跳过，不影响其余有效路径。
        await service.ReconcileFirewallAsync(config, true, false, token);
        await service.ReconcileFirewallAsync(config, true, false, token);
        Assert(wfp.Entries.Single().ExecutablePath == vpn);
        Assert(wfp.Calls.Count(c => c.Blocked && c.Path == vpn) == 1);
        Assert(fake.Firewall.Count == 0 && !ledger.Load().HasEntries);
        var status = service.GetStatus(config, VpnDetectionState.Off, paused: false, campusConnected: true);
        Assert(status.HasActiveLocks && status.LockedFirewallRules.Single().LockedAt != default
            && status.SummaryText == "校园网在线 · 已禁止 1 个已知 VPN 联网");

        // 名单变更热更新：移除旧路径并施加新路径。
        config.PreemptiveLock.KnownVpnExecutablePaths = [updated];
        await service.ReconcileFirewallAsync(config, true, false, token);
        Assert(wfp.Entries.Single().ExecutablePath == updated && wfp.Calls.Contains((vpn, false)));

        // 暂停监控立即清理，恢复后重新施加。
        await service.ReconcileFirewallAsync(config, true, true, token);
        Assert(wfp.Entries.Count == 0);
        await service.ReconcileFirewallAsync(config, true, false, token);
        Assert(wfp.Entries.Count == 1);

        // 离开校园网立即移除并关闭会话。
        var closes = wfp.CloseCount;
        await service.ReconcileFirewallAsync(config, false, false, token);
        Assert(wfp.Entries.Count == 0 && wfp.CloseCount > closes);
        Assert(fake.Firewall.Count == 0 && !ledger.Load().HasEntries);
    }

    private static async Task TestWfpNotPersisted()
    {
        var (service, paths, config, _, wfp) = CreateWithWfp();
        var vpn = Path.Combine(paths.DataDirectory, "VPN.exe");
        var name = NetshNetworkLockExecutor.FirewallRuleName(vpn);
        var token = CancellationToken.None;
        config.PreemptiveLock.KnownVpnExecutablePaths = [vpn];
        await service.ReconcileFirewallAsync(config, true, false, token);
        Assert(wfp.Entries.Count == 1);
        var store = new NetworkLockLedgerStore(paths);
        Assert(!store.Load().HasEntries);
        var script = File.ReadAllText(paths.EmergencyNetworkUnlockScriptPath);
        Assert(!script.Contains("advfirewall", StringComparison.Ordinal) && !script.Contains(name, StringComparison.Ordinal));

        // 进程异常退出后内核已销毁动态规则；重启的服务无残留也不再调用 netsh。
        var wfp2 = new FakeWfp();
        var fake2 = new FakeExecutor();
        using var restarted = new PreemptiveNetworkLockService(store, fake2, new GuardLogger(paths), wfp2);
        await restarted.ReconcileFirewallAsync(config, false, false, token);
        Assert(fake2.Firewall.Count == 0 && wfp2.Entries.Count == 0);
        service.Dispose();
        Assert(wfp.Entries.Count == 0);
    }

    private static async Task TestFirewallEmergencyUnlock()
    {
        var (service, paths, config, fake, wfp) = CreateWithWfp();
        var root = paths.DataDirectory;
        var vpn = Path.Combine(root, "VPN.exe");
        var id = Guid.NewGuid();
        config.SpecialNetwork.Rules = [new() { Enabled = true, Ssids = ["Campus"] }];
        config.PreemptiveLock.ManagedWiredAdapters = [new() { Id = id.ToString(), Name = "Ethernet", Description = "Real" }];
        config.PreemptiveLock.KnownVpnExecutablePaths = [vpn];
        var token = CancellationToken.None;
        await service.ReconcileAsync(config, VpnDetectionState.Active, false, [Wired(id, false, false)], false, token);
        await service.ReconcileFirewallAsync(config, true, false, token);
        var ledger = new NetworkLockLedgerStore(paths);
        Assert(ledger.Load() is { Wifi.Length: 1, WiredIsolationEntries.Length: 1, FirewallEntries.Length: 0 } && wfp.Entries.Count == 1);
        Assert((await service.UnlockAllAsync(config.PreemptiveLock, VpnDetectionState.Active, token, campusConnected: true)).Success);
        Assert(!ledger.Load().HasEntries && fake.Wifi[^1] == ("Campus", false) && wfp.IsolatedInterfaces.Count == 0
            && wfp.Entries.Count == 0);

        // 本次校园网连接期间防回锁；离网重连后恢复。
        await service.ReconcileFirewallAsync(config, true, false, token);
        Assert(wfp.Entries.Count == 0);
        await service.ReconcileFirewallAsync(config, false, false, token);
        await service.ReconcileFirewallAsync(config, true, false, token);
        Assert(wfp.Entries.Count == 1);
        Assert((await service.UnlockAllAsync(config.PreemptiveLock, VpnDetectionState.Off, token, campusConnected: true)).Success);
        service.ConfigurationChanged();
        await service.ReconcileFirewallAsync(config, true, false, token);
        Assert(wfp.Entries.Count == 1);
        Assert((await service.StopAsync(token)).Success);
        Assert(wfp.Entries.Count == 0 && !ledger.Load().HasEntries && fake.Firewall.Count == 0);
    }

    private static async Task TestFirewallPathPolicy()
    {
        var (service, paths, config, _, wfp) = CreateWithWfp();
        var root = paths.DataDirectory;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string[] rejected =
        [
            Path.Combine(windows, "System32", "svchost.exe"), Path.Combine(windows, "VPNName.exe"),
            Path.Combine(root, "PoWeRsHeLl.exe"), Path.Combine(root, "pwsh.exe"), Path.Combine(root, "SearchHost.exe"),
            Path.Combine(root, "VpnCampusGuard.exe"), Environment.ProcessPath!,
            Path.Combine(root, "bad\n.exe"), Path.Combine(root, "bad\r.exe"), Path.Combine(root, "bad\0.exe"),
            Path.Combine(root, "bad\".exe"), Path.Combine(root, "*.exe"), Path.Combine(root, "?.exe"),
            Path.Combine(root, "bad.txt"), "relative.exe"
        ];
        Assert(rejected.All(p => VpnExecutablePathPolicy.TryNormalize(p) is null));
        var vpn = Path.Combine(root, "VPN.exe");
        var alias = Path.Combine(root, "sub", "..", "vpn.EXE");
        Assert(VpnExecutablePathPolicy.Normalize([alias, vpn, .. rejected]).Count == 1);
        var name = NetshNetworkLockExecutor.FirewallRuleName(vpn);
        Assert(name == NetshNetworkLockExecutor.FirewallRuleName(vpn.ToUpperInvariant()));
        Assert(NetshNetworkLockExecutor.IsFirewallRuleName(name));
        Assert(!NetshNetworkLockExecutor.IsFirewallRuleName(name + "\" & echo"));
        config.PreemptiveLock.KnownVpnExecutablePaths = [.. rejected, vpn];
        await service.ReconcileFirewallAsync(config, true, false, CancellationToken.None);
        Assert(wfp.Calls.Count == 1 && wfp.Entries.Single().ExecutablePath == vpn);
    }
    private static Task TestFirewallPresentation()
    {
        Assert(new AutoHideOption<FullscreenHideScope>(FullscreenHideScope.AnyScreen, "任意屏幕").ToString() == "任意屏幕");
        var state = MascotPresentationPolicy.Resolve(false, false, false, false, false, false, true, false, true);
        Assert(state == MascotVisualState.CampusFirewallLocked);
        var presentation = MascotPresentationPolicy.Get(state);
        Assert(presentation.Tone == MascotBubbleTone.Locked
            && presentation.Automatic == "连上校园网啦，已知 VPN 也提前禁网守好啦，咕噜~"
            && presentation.Hover == "校园网受保护 · 已提前禁止已知 VPN 联网"
            && presentation.Poke.SequenceEqual(["校园网在线，已知 VPN 都被本鱼挡在门外啦~", "放心用校园网吧，误点 VPN 也不会漏流量，咕噜！"]));
        Assert(MascotPresentationPolicy.ShouldAutoBubble(state, true));
        Assert(MascotPresentationPolicy.Resolve(false, false, false, false, false, true, false, true, true)
            == MascotVisualState.PreemptiveLocked);
        return Task.CompletedTask;
    }

    private static (PreemptiveNetworkLockService Service, AppPaths Paths, AppConfig Config, FakeExecutor Fake) Create()
    {
        var root = Temp(); var paths = new AppPaths(root, root); var fake = new FakeExecutor();
        var logger = new GuardLogger(paths);
        var service = new PreemptiveNetworkLockService(new NetworkLockLedgerStore(paths), fake, logger, new FakeWfp());
        return (service, paths, AppConfig.CreateDefault(), fake);
    }

    private static (PreemptiveNetworkLockService Service, AppPaths Paths, AppConfig Config, FakeExecutor Fake, FakeWfp Wfp) CreateWithWfp()
    {
        var root = Temp(); var paths = new AppPaths(root, root); var fake = new FakeExecutor(); var wfp = new FakeWfp();
        var service = new PreemptiveNetworkLockService(new NetworkLockLedgerStore(paths), fake, new GuardLogger(paths), wfp);
        return (service, paths, AppConfig.CreateDefault(), fake, wfp);
    }

    private static AdapterClassifier.WiredAdapter Wired(Guid id, bool up, bool active, ulong luid = 0x0006000000000001UL, uint index = 3) =>
        new(id, "Ethernet", "Real", up ? OperationalStatus.Up : OperationalStatus.Down, true, !up, active, true, luid, index);
    private static string Temp() { var path = Path.Combine(Path.GetTempPath(), "VpnCampusGuard.Tests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static void Assert(bool condition) { if (!condition) throw new InvalidOperationException("断言失败"); }

    private sealed class FakeViewModelCoordinator : IGuardCoordinator
    {
        public AppConfig Config { get; set; } = AppConfig.CreateDefault();
        public AppConfig CurrentConfig => Config;
        public GuardStateSnapshot CurrentSnapshot { get; set; } = GuardStateSnapshot.CreateInitial(string.Empty, string.Empty);
        public IReadOnlyList<WiredAdapterCandidate> WiredAdapters { get; set; } = [];
        public string DataDirectory => string.Empty;
        public string LogsDirectory => string.Empty;
        public event EventHandler<GuardStateSnapshot>? StateChanged { add { } remove { } }
        public event EventHandler<GuardLogEntry>? LogAdded { add { } remove { } }
        public void SetFloatingWindowHandle(IntPtr hwnd) { }
        public void RefreshAutoHideState() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task<GuardStateSnapshot> ForceScanNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(CurrentSnapshot);
        public Task<OperationResult> ExecuteManualCloseVpnAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Ok(string.Empty));
        public Task<OperationResult> EmergencyClearSystemProxyAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Ok(string.Empty));
        public void PauseMonitoring(TimeSpan duration) { }
        public void ResumeMonitoring() { }
        public Task<OperationResult> UpdateConfigAsync(AppConfig newConfig, CancellationToken cancellationToken = default,
            IReadOnlyCollection<string>? removedVpnPaths = null)
        {
            Config = newConfig.Clone();
            return Task.FromResult(OperationResult.Ok(string.Empty));
        }
        public Task<OperationResult> SetAutoStartAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            Config.AutoStartEnabled = enabled;
            return Task.FromResult(OperationResult.Ok(string.Empty));
        }
        public bool QueryAutoStartTaskExists() => false;
        public CurrentNetworkProfileSnapshot CaptureCurrentPhysicalNetworks() => new();
        public IReadOnlyList<NetworkAdapterInventoryItem> GetAllNetworkAdapters() => [];
        public IReadOnlyList<WiredAdapterCandidate> GetPhysicalWiredAdapters() => WiredAdapters;
        public Task<OperationResult> UnlockAllNetworkLocksAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Ok(string.Empty));
        public Task<OperationResult> SetManualWiredIsolationAsync(bool isolated, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Ok(string.Empty));
        public IReadOnlyList<RunningProcessCandidate> GetRunningProcessCandidates(bool distinguishExecutablePaths = false) => [];
        public IReadOnlyList<GuardLogEntry> GetRecentLogs(int maxCount = 200) => [];
        public void ClearLogs() { }
        public void Dispose() { }
    }

    private sealed class FakeWfp : IWfpOutboundBlocker
    {
        public readonly List<(string Path, bool Blocked)> Calls = [];
        public readonly HashSet<string> Missing = new(StringComparer.OrdinalIgnoreCase);
        public int CloseCount;
        private readonly Dictionary<string, WfpBlockedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, WfpIsolatedInterface> _isolated = [];
        public IReadOnlyList<WfpBlockedEntry> Entries => _entries.Values.ToArray();
        public IReadOnlyList<WfpIsolatedInterface> IsolatedInterfaces => _isolated.Values.ToArray();
        public WfpBlockResult Add(string executablePath, string ruleName)
        {
            Calls.Add((executablePath, true));
            if (Missing.Contains(executablePath))
                return new(WfpBlockOutcome.SkippedMissingFile, executablePath, "missing");
            _entries[executablePath] = new(ruleName, executablePath, DateTimeOffset.Now, 1, 2);
            return new(WfpBlockOutcome.Applied, executablePath, null, 1, 2);
        }
        public bool Remove(string executablePath)
        {
            Calls.Add((executablePath, false));
            _entries.Remove(executablePath);
            return true;
        }
        public bool AddInterfaceIsolation(Guid adapterId, ulong interfaceLuid, uint interfaceIndex, string adapterName)
        {
            _isolated[adapterId] = new(adapterId, interfaceLuid, interfaceIndex, adapterName, [101, 102]);
            return true;
        }
        public bool RemoveInterfaceIsolation(Guid adapterId)
        {
            _isolated.Remove(adapterId);
            return true;
        }
        public void ClearInterfaceIsolations() => _isolated.Clear();
        public void ClearAppBlocks() { CloseCount++; _entries.Clear(); }
        public void ClearAndClose() { CloseCount++; _entries.Clear(); _isolated.Clear(); }
        public void ClearAllAndClose() => ClearAndClose();
        public void Dispose() => ClearAndClose();
    }

    private sealed class FakeExecutor : INetworkLockExecutor
    {
        public readonly List<(string Ssid, bool Blocked)> Wifi = [];
        public readonly List<(Guid Id, bool Enabled)> Wired = [];
        public readonly List<(string Name, string Path, bool Blocked)> Firewall = [];
        public readonly List<(uint Index, bool V4Auto, uint V4Metric, bool V6Auto, uint V6Metric)> MetricCalls = [];
        public (bool HasV4, bool V4Auto, uint V4Metric, bool HasV6, bool V6Auto, uint V6Metric) CurrentMetric = (true, true, 5, true, true, 0);
        public int FlushDnsCount;
        public Func<string, bool, LockCommandResult>? WifiHook;
        public Func<bool, uint, LockCommandResult>? MetricHook;
        public Task<LockCommandResult> SetFirewallBlockAsync(string ruleName, string executablePath, bool blocked, CancellationToken token)
        {
            Firewall.Add((ruleName, executablePath, blocked));
            return Task.FromResult(LockCommandResult.Ok);
        }
        public Task<LockCommandResult> SetWifiBlockAsync(string ssid, bool blocked, CancellationToken token)
        {
            Wifi.Add((ssid, blocked));
            return Task.FromResult(WifiHook?.Invoke(ssid, blocked) ?? LockCommandResult.Ok);
        }
        public Task<LockCommandResult> SetWiredEnabledAsync(LockedWiredAdapterInfo adapter, bool enabled, CancellationToken token)
        {
            Wired.Add((Guid.Parse(adapter.Id), enabled));
            return Task.FromResult(LockCommandResult.Ok);
        }
        public (bool HasV4, bool V4Auto, uint V4Metric, bool HasV6, bool V6Auto, uint V6Metric) ReadInterfaceMetric(ulong luid, uint interfaceIndex) => CurrentMetric;
        public Task<LockCommandResult> SetInterfaceMetricAsync(uint interfaceIndex, ulong luid, bool hasV4, bool v4Auto, uint v4Metric, bool hasV6, bool v6Auto, uint v6Metric, CancellationToken token)
        {
            MetricCalls.Add((interfaceIndex, v4Auto, v4Metric, v6Auto, v6Metric));
            return Task.FromResult(MetricHook?.Invoke(v4Auto, v4Metric) ?? LockCommandResult.Ok);
        }
        public bool FlushDnsCache() { FlushDnsCount++; return true; }
        public void RestoreSystemProxyIfNeeded() { }
    }
}


