using System.Diagnostics;
using System.Text.Json;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;

namespace VpnCampusGuard.Tests;

internal static partial class Program
{
    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException($"等待条件超时（{timeoutMs}ms）。");
            await Task.Delay(12).ConfigureAwait(false);
        }
    }

    private static void CleanupTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 忽略临时目录清理中的瞬态句柄占用。
        }
    }

    private static Task TestSettingsNavigation()
    {
        var model = CreateViewModel(new FakeViewModelCoordinator());
        Assert(!model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.CampusProtection);
        model.OpenSettings(SettingsSection.MascotAutoHide);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.MascotAutoHide);
        model.OpenOverview();
        Assert(!model.IsSettingsViewOpen);
        model.OpenSettings();
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.MascotAutoHide);

        model.OpenOverview();
        model.OpenSettingsCommand.Execute(SettingsSection.VpnApps);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.VpnApps);
        model.SelectedSettingsSection = SettingsSection.GeneralUpdate;
        model.OpenOverview();
        model.OpenSettingsCommand.Execute(null);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.GeneralUpdate);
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
        var coordinator = new FakeViewModelCoordinator();
        var model = CreateViewModel(coordinator);
        model.OpenSettings(SettingsSection.GeneralUpdate);
        model.UpdateCustomMirrorPrefix = "invalid";
        await model.SaveCurrentConfigAsync();

        // 非法镜像地址：保留用户输入与当前分类，给出行内提示，磁盘仍保留空的合法值。
        Assert(model.UpdateCustomMirrorPrefix == "invalid" && model.HasUpdateMirrorValidationHint && model.IsAutoSaveError);
        Assert(coordinator.Config.Update.CustomMirrorPrefix == string.Empty);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.GeneralUpdate);

        // 手动丢弃仍会回滚到已保存的合法值。
        model.DiscardPendingChanges();
        Assert(!model.HasPendingChanges && model.UpdateCustomMirrorPrefix == string.Empty);
        Assert(!model.HasUpdateMirrorValidationHint && !model.IsAutoSaveError);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.GeneralUpdate);
    }

    private static async Task TestSettingsDraftDiscard()
    {
        var coordinator = new FakeViewModelCoordinator();
        var model = CreateViewModel(coordinator, autoSaveDebounce: TimeSpan.FromSeconds(30));

        // 开关类改动立即落盘，不受后续丢弃影响。
        model.DetectSystemProxy = false;
        model.IsAlertOnlyConflictMode = true;
        model.HideOnFullscreenOrGame = false;
        Assert(!model.HasPendingChanges && !coordinator.Config.VpnDetection.DetectSystemProxy
            && coordinator.Config.ConflictMode == ConflictActionMode.AlertOnly
            && !coordinator.Config.AutoHide.HideOnFullscreenOrGame);

        // 文本类改动仍在防抖期内：丢弃只回滚这部分未落盘草稿。
        model.ExcludedFullscreenProcessesText = "draft-exclusion";
        model.SelectedSpecialRule!.Name = "草稿网络";
        model.UpdateCustomMirrorPrefix = "https://draft.example/";
        Assert(model.HasPendingChanges && coordinator.Config.AutoHide.ExcludedFullscreenProcesses.Count == 0);

        model.DiscardPendingChanges();

        Assert(!model.HasPendingChanges && model.ExcludedFullscreenProcessesText == string.Empty);
        Assert(model.SpecialNetworkRules.Single().Name != "草稿网络" && model.UpdateCustomMirrorPrefix == string.Empty);
        Assert(!model.DetectSystemProxy && model.IsAlertOnlyConflictMode && !model.HideOnFullscreenOrGame);
        Assert(coordinator.Config.Update.CustomMirrorPrefix == string.Empty);
        await Task.CompletedTask;
    }

    private static async Task TestMascotInstantPreferencesAutoSave()
    {
        var coordinator = new FakeViewModelCoordinator();
        var model = CreateViewModel(coordinator, autoSaveDebounce: TimeSpan.FromMilliseconds(40));
        var changed = new HashSet<string?>();
        model.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        model.MascotEdgeDockEnabled = false;
        model.IsPositionLocked = true;
        model.MascotWheelZoomEnabled = false;
        model.MascotPhysicsFeedbackEnabled = false;
        model.MascotTaskbarWalkEnabled = false;
        model.MascotBodyZoneInteractionEnabled = false;
        model.MascotGoldenSpinEnabled = false;
        model.MascotClickSoundEnabled = false;
        model.MascotHourlyCareEnabled = false;
        model.MascotStatusGlowEnabled = false;
        model.MascotQuickNetworkMenuEnabled = false;
        Assert(!model.HasPendingChanges);

        // 滑块属于防抖类：先挂起，随后由后续即时开关或显式 Flush 一并落盘。
        model.MascotScale = 1.3;
        Assert(model.HasPendingChanges);
        await model.FlushAutoSaveAsync();
        Assert(!model.HasPendingChanges && coordinator.Config.FloatingWindow.MascotScale == 1.3);

        // 模拟桌宠菜单和滚轮从窗口侧写入，再确认设置页收到更新。
        var result = await model.UpdatePreferenceAsync(config =>
        {
            config.FloatingWindow.CustomLeft = 41;
            config.FloatingWindow.MascotScale = 1.42;
            config.FloatingWindow.MascotWheelZoomEnabled = true;
        });
        Assert(result.Success && model.MascotScale == 1.42 && model.MascotWheelZoomEnabled && !model.HasPendingChanges);
        Assert(changed.Contains(nameof(model.MascotScalePercentText)));
        Assert(changed.IsSupersetOf(new[] { nameof(model.MascotEdgeDockEnabled),
            nameof(model.IsPositionLocked),
            nameof(model.MascotWheelZoomEnabled),
            nameof(model.MascotPhysicsFeedbackEnabled),
            nameof(model.MascotTaskbarWalkEnabled),
            nameof(model.MascotBodyZoneInteractionEnabled),
            nameof(model.MascotGoldenSpinEnabled),
            nameof(model.MascotClickSoundEnabled),
            nameof(model.MascotHourlyCareEnabled),
            nameof(model.MascotStatusGlowEnabled),
            nameof(model.MascotQuickNetworkMenuEnabled) }));

        // 之后的普通设置自动保存不得把悬浮窗/桌宠偏好回滚。
        model.DetectSystemProxy = false;
        Assert(!model.HasPendingChanges && !coordinator.Config.VpnDetection.DetectSystemProxy);
        Assert(coordinator.Config.FloatingWindow is
        {
            CustomLeft: 41, MascotScale: 1.42, MascotEdgeDockEnabled: false, IsPositionLocked: true,
            MascotPhysicsFeedbackEnabled: false, MascotTaskbarWalkEnabled: false, MascotBodyZoneInteractionEnabled: false,
            MascotGoldenSpinEnabled: false, MascotClickSoundEnabled: false, MascotHourlyCareEnabled: false,
            MascotStatusGlowEnabled: false, MascotQuickNetworkMenuEnabled: false, MascotWheelZoomEnabled: true
        });
    }

    private static async Task TestAutoSaveGradingDebounceAndFlush()
    {
        var coordinator = new FakeViewModelCoordinator();
        var model = CreateViewModel(
            coordinator,
            autoSaveDebounce: TimeSpan.FromMilliseconds(250),
            savedHintDuration: TimeSpan.FromMilliseconds(600));

        // 1) 开关 / 单选 / 下拉框 / 规则项勾选 / 列表增删：无需等待防抖，立即落盘并展示 "✓ 已自动保存"
        var writesBeforeImmediate = coordinator.UpdateConfigCallCount;

        model.SpecialNetworkEnabled = false;
        Assert(!model.HasPendingAutoSave && !coordinator.Config.SpecialNetwork.Enabled);
        Assert(model.AutoSaveHintText == "✓ 已自动保存" && model.IsAutoSaveHintVisible && !model.IsAutoSaveError);
        Assert(coordinator.UpdateConfigCallCount == writesBeforeImmediate + 1);

        model.IsAlertOnlyConflictMode = true;
        Assert(!model.HasPendingAutoSave && coordinator.Config.ConflictMode == ConflictActionMode.AlertOnly);
        Assert(model.AutoSaveHintText == "✓ 已自动保存" && !model.IsAutoSaveError);

        model.IsProcessPresenceMode = true;
        Assert(!model.HasPendingAutoSave && coordinator.Config.VpnDetectionMode == VpnDetectionMode.ProcessPresenceTriggers);

        model.FullscreenScope = FullscreenHideScope.SameScreenAsFloatingWindow;
        model.UpdateDownloadRouteMode = UpdateDownloadRouteMode.DomesticMirrorFirst;
        Assert(!model.HasPendingAutoSave
            && coordinator.Config.AutoHide.FullscreenScope == FullscreenHideScope.SameScreenAsFloatingWindow
            && coordinator.Config.Update.DownloadRouteMode == UpdateDownloadRouteMode.DomesticMirrorFirst);

        model.AddSpecialRuleCommand.Execute(null);
        Assert(!model.HasPendingAutoSave && coordinator.Config.SpecialNetwork.Rules.Count == 2 && model.HasMultipleSpecialRules);
        model.DeleteSpecialRuleCommand.Execute(null);
        Assert(!model.HasPendingAutoSave && coordinator.Config.SpecialNetwork.Rules.Count == 1 && !model.HasMultipleSpecialRules);

        model.NewAutoHidePattern = "mpv.exe";
        model.NewAutoHideDisplayName = "播放器";
        model.NewAutoHideMatchMode = AutoHideAppMatchMode.WhenForeground;
        model.AddAutoHideRuleCommand.Execute(null);
        Assert(!model.HasPendingAutoSave && coordinator.Config.AutoHide.CustomBlockRules.Single() is
            { Pattern: "mpv.exe", DisplayName: "播放器", MatchMode: AutoHideAppMatchMode.WhenForeground });

        model.AutoHideRules.Single().MatchMode = AutoHideAppMatchMode.WhenRunning;
        Assert(!model.HasPendingAutoSave
            && coordinator.Config.AutoHide.CustomBlockRules.Single().MatchMode == AutoHideAppMatchMode.WhenRunning);

        model.RemoveAutoHideRuleCommand.Execute(model.AutoHideRules.Single());
        Assert(!model.HasPendingAutoSave && coordinator.Config.AutoHide.CustomBlockRules.Count == 0);

        // 2) 连续快速修改文本与滑块：防抖期内不提前写盘，防抖结束后合并为单次写盘
        model.SpecialNetworkEnabled = true;
        Assert(!model.HasPendingAutoSave);
        var writesBeforeDebounce = coordinator.UpdateConfigCallCount;

        model.PrimaryCampusSsidsText = "Campus";
        model.PrimaryCampusSsidsText = "Campus-A";
        model.PrimaryCampusSsidsText = "Campus-WiFi, Campus-5G";
        model.SelectedSpecialRule!.CidrSubnetsText = "10.20.0.0/16";
        model.ExcludedFullscreenProcessesText = "obs";
        model.ExcludedFullscreenProcessesText = "obs.exe, potplayer";
        model.PollingIntervalSeconds = 5;
        model.DebounceConfirmMs = 450;

        Assert(model.HasPendingAutoSave && coordinator.UpdateConfigCallCount == writesBeforeDebounce);

        await WaitUntilAsync(() => !model.HasPendingAutoSave);
        Assert(coordinator.UpdateConfigCallCount == writesBeforeDebounce + 1);
        Assert(coordinator.Config.SpecialNetwork.Rules[0].Ssids.SequenceEqual(["Campus-WiFi", "Campus-5G"]));
        Assert(coordinator.Config.SpecialNetwork.Rules[0].CidrSubnets.SequenceEqual(["10.20.0.0/16"]));
        Assert(coordinator.Config.AutoHide.ExcludedFullscreenProcesses.SequenceEqual(["obs", "potplayer"]));
        Assert(coordinator.Config.PollingIntervalMs == 5000 && coordinator.Config.DebounceConfirmMs == 450);
        Assert(model.AutoSaveHintText == "✓ 已自动保存" && model.IsAutoSaveHintVisible && !model.IsAutoSaveError);

        // 3) 防抖计时结束前显式调用 FlushAutoSaveAsync()：立即落盘，取消原计时器且不产生二次写盘
        var longDebounceModel = CreateViewModel(
            coordinator,
            autoSaveDebounce: TimeSpan.FromSeconds(5),
            savedHintDuration: TimeSpan.FromMilliseconds(300));
        var writesBeforeManualFlush = coordinator.UpdateConfigCallCount;

        longDebounceModel.PrimaryCampusSsidsText = "Draft-1";
        longDebounceModel.PrimaryCampusSsidsText = "Flushed-Campus-SSID";
        longDebounceModel.SelectedSpecialRule!.DnsSuffixesText = "stu.edu.cn";
        Assert(longDebounceModel.HasPendingAutoSave && coordinator.UpdateConfigCallCount == writesBeforeManualFlush);

        var flushResult = await longDebounceModel.FlushAutoSaveAsync();
        Assert(flushResult.Success && !longDebounceModel.HasPendingAutoSave);
        Assert(coordinator.UpdateConfigCallCount == writesBeforeManualFlush + 1);
        Assert(coordinator.Config.SpecialNetwork.Rules[0].Ssids.SequenceEqual(["Flushed-Campus-SSID"]));
        Assert(coordinator.Config.SpecialNetwork.Rules[0].DnsSuffixes.SequenceEqual(["stu.edu.cn"]));

        await Task.Delay(70);
        Assert(coordinator.UpdateConfigCallCount == writesBeforeManualFlush + 1);

        // 4) 退出前调用 FinishWritesAsync()：自动 Flush 未完成的防抖改动并关闭写入闸门
        var writesBeforeFinish = coordinator.UpdateConfigCallCount;
        longDebounceModel.PrimaryCampusSsidsText = "Exit-Guaranteed-SSID";
        longDebounceModel.ExcludedFullscreenProcessesText = "vlc.exe, steam";
        Assert(longDebounceModel.HasPendingAutoSave && coordinator.UpdateConfigCallCount == writesBeforeFinish);

        await longDebounceModel.FinishWritesAsync();
        Assert(!longDebounceModel.HasPendingAutoSave);
        Assert(coordinator.UpdateConfigCallCount == writesBeforeFinish + 1);
        Assert(coordinator.Config.SpecialNetwork.Rules[0].Ssids.SequenceEqual(["Exit-Guaranteed-SSID"]));
        Assert(coordinator.Config.AutoHide.ExcludedFullscreenProcesses.SequenceEqual(["vlc", "steam"]));

        // 5) 保存成功提示在短淡隐周期后自动收起
        var fadeCoordinator = new FakeViewModelCoordinator();
        var fadeModel = CreateViewModel(
            fadeCoordinator,
            autoSaveDebounce: TimeSpan.FromMilliseconds(20),
            savedHintDuration: TimeSpan.FromMilliseconds(40));
        fadeModel.PlayAlertSound = false;
        Assert(fadeModel.IsAutoSaveHintVisible && fadeModel.AutoSaveHintText == "✓ 已自动保存");
        await WaitUntilAsync(() => !fadeModel.IsAutoSaveHintVisible);
    }

    private static async Task TestCaretStabilityAndPartialMirrorValidation()
    {
        var coordinator = new FakeViewModelCoordinator();
        coordinator.Config.AutoHide.CustomBlockRules =
        [
            new AutoHideAppRule { Pattern = "game*", DisplayName = "游戏", Enabled = true }
        ];
        var model = CreateViewModel(
            coordinator,
            autoSaveDebounce: TimeSpan.FromMilliseconds(40),
            savedHintDuration: TimeSpan.FromMilliseconds(500));

        // 1) 防光标跳动：后台自动保存后集合引用、当前选中项引用与正在输入中的未裁剪字符串均保持原样
        var specialCollectionRef = model.SpecialNetworkRules;
        var processCollectionRef = model.ProcessRules;
        var autoHideCollectionRef = model.AutoHideRules;
        var selectedSpecialRef = model.SelectedSpecialRule!;
        var firstProcessRuleRef = model.ProcessRules[0];
        var firstAutoHideRuleRef = model.AutoHideRules[0];

        selectedSpecialRef.Name = "  主教学楼网络  ";
        model.PrimaryCampusSsidsText = "Teaching-WiFi, ";
        firstProcessRuleRef.DisplayName = "  Clash 客户端（输入中） ";
        firstAutoHideRuleRef.DisplayName = "  全屏游戏（输入中） ";
        model.ExcludedFullscreenProcessesText = "obs64.exe, ";

        await WaitUntilAsync(() => !model.HasPendingAutoSave);

        Assert(ReferenceEquals(specialCollectionRef, model.SpecialNetworkRules));
        Assert(ReferenceEquals(processCollectionRef, model.ProcessRules));
        Assert(ReferenceEquals(autoHideCollectionRef, model.AutoHideRules));
        Assert(ReferenceEquals(selectedSpecialRef, model.SelectedSpecialRule));
        Assert(ReferenceEquals(firstProcessRuleRef, model.ProcessRules[0]));
        Assert(ReferenceEquals(firstAutoHideRuleRef, model.AutoHideRules[0]));

        Assert(selectedSpecialRef.Name == "  主教学楼网络  ");
        Assert(selectedSpecialRef.SsidsText == "Teaching-WiFi, " && model.PrimaryCampusSsidsText == "Teaching-WiFi, ");
        Assert(firstProcessRuleRef.DisplayName == "  Clash 客户端（输入中） ");
        Assert(firstAutoHideRuleRef.DisplayName == "  全屏游戏（输入中） ");
        Assert(model.ExcludedFullscreenProcessesText == "obs64.exe, ");

        Assert(coordinator.Config.SpecialNetwork.Rules[0].Name == "主教学楼网络");
        Assert(coordinator.Config.SpecialNetwork.Rules[0].Ssids.SequenceEqual(["Teaching-WiFi"]));
        Assert(coordinator.Config.AutoHide.ExcludedFullscreenProcesses.SequenceEqual(["obs64"]));

        // 2) 首屏空规则列表下输入 PrimaryCampusSsidsText 自动新建主规则并更新大白话摘要
        model.DeleteSpecialRuleCommand.Execute(null);
        Assert(model.SpecialNetworkRules.Count == 0 && model.SelectedSpecialRule is null);
        Assert(model.PrimaryCampusSummaryText.Contains("尚未设置校园网特征", StringComparison.Ordinal));

        model.PrimaryCampusSsidsText = "Library-WiFi, Dorm-WiFi";
        await model.FlushAutoSaveAsync();
        Assert(model.SpecialNetworkRules.Count == 1 && model.SelectedSpecialRule is not null);
        Assert(model.PrimaryCampusSummaryText == "当前已生效识别条件：Wi-Fi 名称 2 项");

        // 3) 半截非法自定义镜像地址：温和行内提示 + IsAutoSaveError，不清空用户输入，其余配置照常落盘并保留原合法镜像
        model.UpdateCustomMirrorPrefix = "https://initial-mirror.example/";
        await model.FlushAutoSaveAsync();
        Assert(!model.IsAutoSaveError && !model.HasUpdateMirrorValidationHint
            && model.UpdateMirrorValidationHint == string.Empty);
        Assert(coordinator.Config.Update.CustomMirrorPrefix == "https://initial-mirror.example/");

        foreach (var partialMirror in new[] { "http", "https://" })
        {
            model.UpdateCustomMirrorPrefix = partialMirror;
            Assert(model.UpdateCustomMirrorPrefix == partialMirror);
            Assert(model.HasUpdateMirrorValidationHint && !string.IsNullOrWhiteSpace(model.UpdateMirrorValidationHint));
            Assert(model.IsAutoSaveError && model.IsAutoSaveHintVisible
                && model.AutoSaveHintText == model.UpdateMirrorValidationHint);

            // 修改其余合法配置：照常落盘，磁盘仍保留上一次合法镜像地址
            var nextSound = !model.PlayAlertSound;
            model.PlayAlertSound = nextSound;
            await model.FlushAutoSaveAsync();

            Assert(model.UpdateCustomMirrorPrefix == partialMirror);
            Assert(model.HasUpdateMirrorValidationHint && model.IsAutoSaveError);
            Assert(coordinator.Config.PlayAlertSound == nextSound);
            Assert(coordinator.Config.Update.CustomMirrorPrefix == "https://initial-mirror.example/");
        }

        // 输入改回合法 https://mirror.example/ 后：恢复自动保存并清空错误提示
        model.UpdateCustomMirrorPrefix = "https://mirror.example/";
        await WaitUntilAsync(() => !model.HasPendingAutoSave);
        Assert(model.UpdateCustomMirrorPrefix == "https://mirror.example/");
        Assert(!model.IsAutoSaveError && !model.HasUpdateMirrorValidationHint
            && model.UpdateMirrorValidationHint == string.Empty);
        Assert(model.AutoSaveHintText == "✓ 已自动保存");
        Assert(coordinator.Config.Update.CustomMirrorPrefix == "https://mirror.example/");
    }

    private static Task TestUnifiedVpnDualWritePolicy()
    {
        var root = Temp();
        try
        {
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var novelExe = Path.Combine(root, "AstralTunnel.exe");
            var clashCoveredExe = Path.Combine(root, "clash-verge-service.exe");
            var clashWhenDisabledExe = Path.Combine(root, "clash-standalone.exe");
            var manualCustomExe = Path.Combine(root, "NebulaProxy.exe");
            var manualMihomoExe = Path.Combine(root, "mihomo-win64.exe");
            var systemSvchostExe = Path.Combine(windowsDir, "System32", "svchost.exe");
            var systemPowershellExe = Path.Combine(root, "powershell.exe");
            var selfExe = Path.Combine(root, "VpnCampusGuard.exe");

            var coordinator = new FakeViewModelCoordinator();
            var model = CreateViewModel(coordinator, autoSaveDebounce: TimeSpan.FromMilliseconds(30));
            var initialRuleCount = model.ProcessRules.Count;

            // 1) AddUnifiedVpnPrograms：
            //    - 未被现有启用规则覆盖的新 VPN：同时写入 KnownVpnExecutablePaths + 新增启用态 ProcessRules；
            //    - 已被 clash* 通配符覆盖的进程：写入 KnownVpnExecutablePaths，但不重复添加 ProcessRules；
            //    - 读不到 .exe 路径但进程名有效：仍补入 ProcessRules；
            //    - 系统关键进程与自身路径：双侧均拒绝。
            model.AddUnifiedVpnPrograms(
            [
                new RunningProcessCandidate
                {
                    ProcessName = "AstralTunnel.exe",
                    SampleWindowTitle = "Astral Client",
                    ExecutablePath = novelExe
                },
                new RunningProcessCandidate
                {
                    ProcessName = "clash-verge-service",
                    SampleWindowTitle = "Clash Service",
                    ExecutablePath = clashCoveredExe
                },
                new RunningProcessCandidate
                {
                    ProcessName = "campus-helper-vpn",
                    SampleWindowTitle = "Helper",
                    ExecutablePath = null
                },
                new RunningProcessCandidate
                {
                    ProcessName = "svchost",
                    ExecutablePath = systemSvchostExe
                },
                new RunningProcessCandidate
                {
                    ProcessName = "powershell",
                    ExecutablePath = systemPowershellExe
                },
                new RunningProcessCandidate
                {
                    ProcessName = "VpnCampusGuard",
                    ExecutablePath = selfExe
                }
            ]);

            Assert(!model.HasPendingAutoSave);
            var savedPaths = coordinator.Config.PreemptiveLock.KnownVpnExecutablePaths;
            Assert(savedPaths.Count == 2
                && savedPaths.Contains(novelExe, StringComparer.OrdinalIgnoreCase)
                && savedPaths.Contains(clashCoveredExe, StringComparer.OrdinalIgnoreCase));
            Assert(model.KnownVpnPrograms.Count == 2);

            // 仅补入 astraltunnel 与 campus-helper-vpn 两条进程规则，clash-verge-service 不重复添加，系统进程不入列
            Assert(model.ProcessRules.Count == initialRuleCount + 2);
            Assert(model.ProcessRules.Any(r =>
                r.Pattern == "AstralTunnel" && r.DisplayName == "AstralTunnel (Astral Client)"
                && r.Enabled && !r.ForceTriggerByProcess && !r.IsBuiltIn));
            Assert(model.ProcessRules.Any(r =>
                r.Pattern == "campus-helper-vpn" && r.DisplayName == "campus-helper-vpn (Helper)"
                && r.Enabled && !r.ForceTriggerByProcess && !r.IsBuiltIn));
            Assert(!model.ProcessRules.Any(r => string.Equals(r.Pattern, "clash-verge-service", StringComparison.OrdinalIgnoreCase)));
            Assert(!model.ProcessRules.Any(r => string.Equals(r.Pattern, "svchost", StringComparison.OrdinalIgnoreCase)));
            Assert(coordinator.Config.VpnDetection.ProcessRules.Count == initialRuleCount + 2);

            // 若现有 clash* 规则处于禁用态，则新添加的 clash-standalone 未被启用规则覆盖，应自动补入启用态规则
            var builtInClash = model.ProcessRules.Single(r => r.Pattern == "clash*");
            builtInClash.Enabled = false;
            model.AddUnifiedVpnPrograms(
            [
                new RunningProcessCandidate { ProcessName = "clash-standalone", ExecutablePath = clashWhenDisabledExe }
            ]);
            Assert(coordinator.Config.PreemptiveLock.KnownVpnExecutablePaths.Contains(clashWhenDisabledExe, StringComparer.OrdinalIgnoreCase));
            Assert(model.ProcessRules.Any(r => r.Pattern == "clash-standalone" && r.Enabled));
            builtInClash.Enabled = true;

            // 2) AddUnifiedVpnExecutables：手动选 .exe 文件同样双向生效，已由 mihomo* 覆盖的不重复加规则，拒绝系统进程
            var rulesBeforeManualExe = model.ProcessRules.Count;
            model.AddUnifiedVpnExecutables([manualCustomExe, manualMihomoExe, systemSvchostExe, " "]);
            Assert(!model.HasPendingAutoSave);
            Assert(coordinator.Config.PreemptiveLock.KnownVpnExecutablePaths.Contains(manualCustomExe, StringComparer.OrdinalIgnoreCase));
            Assert(coordinator.Config.PreemptiveLock.KnownVpnExecutablePaths.Contains(manualMihomoExe, StringComparer.OrdinalIgnoreCase));
            Assert(!coordinator.Config.PreemptiveLock.KnownVpnExecutablePaths.Contains(systemSvchostExe, StringComparer.OrdinalIgnoreCase));
            Assert(model.ProcessRules.Count == rulesBeforeManualExe + 1);
            Assert(model.ProcessRules.Any(r => r.Pattern == "NebulaProxy" && r.Enabled && !r.IsBuiltIn));
            Assert(!model.ProcessRules.Any(r => string.Equals(r.Pattern, "mihomo-win64", StringComparison.OrdinalIgnoreCase)));

            // GetVpnFirewallCandidates 准确标记已监控状态
            var unmonitoredExe = Path.Combine(root, "BrandNewVpn.exe");
            coordinator.RunningCandidates =
            [
                new RunningProcessCandidate { ProcessName = "nebulaproxy", ExecutablePath = manualCustomExe },
                new RunningProcessCandidate { ProcessName = "verge-alpha", ExecutablePath = Path.Combine(root, "verge-alpha.exe") },
                new RunningProcessCandidate { ProcessName = "brandnewvpn", ExecutablePath = unmonitoredExe }
            ];
            var candidates = model.GetVpnFirewallCandidates();
            Assert(candidates[0].AlreadyMonitored && candidates[1].AlreadyMonitored && !candidates[2].AlreadyMonitored);

            // 3) VpnRuleMergePolicy.MergeIntoConfig（新手引导合一双写共享逻辑）
            var onboardingConfig = AppConfig.CreateDefault();
            var onboardingNovelExe = Path.Combine(root, "OnboardingVpn.exe");
            var onboardingSingBoxExe = Path.Combine(root, "sing-box-core.exe");
            onboardingConfig.PreemptiveLock.ExcludedVpnExecutablePaths = [onboardingNovelExe];
            var onboardingInitialRules = onboardingConfig.VpnDetection.ProcessRules.Count;

            var summary = VpnRuleMergePolicy.MergeIntoConfig(
                onboardingConfig,
                [
                    new RunningProcessCandidate
                    {
                        ProcessName = "OnboardingVpn.exe",
                        SampleWindowTitle = "Onboarding",
                        ExecutablePath = onboardingNovelExe
                    },
                    new RunningProcessCandidate
                    {
                        ProcessName = "sing-box-core",
                        ExecutablePath = onboardingSingBoxExe
                    },
                    new RunningProcessCandidate
                    {
                        ProcessName = "pathless-tunnel",
                        ExecutablePath = ""
                    },
                    new RunningProcessCandidate
                    {
                        ProcessName = "cmd",
                        ExecutablePath = Path.Combine(windowsDir, "System32", "cmd.exe")
                    }
                ]);

            Assert(summary is { AddedPaths: 2, AddedProcessRules: 2, UnavailablePaths: 1, RejectedPaths: 1, HasChanges: true });
            Assert(!onboardingConfig.PreemptiveLock.ExcludedVpnExecutablePaths.Contains(onboardingNovelExe, StringComparer.OrdinalIgnoreCase));
            Assert(onboardingConfig.PreemptiveLock.KnownVpnExecutablePaths.SequenceEqual([onboardingNovelExe, onboardingSingBoxExe]));
            Assert(onboardingConfig.VpnDetection.ProcessRules.Count == onboardingInitialRules + 2);
            Assert(onboardingConfig.VpnDetection.ProcessRules.Any(r => r.Pattern == "OnboardingVpn" && r.Enabled));
            Assert(onboardingConfig.VpnDetection.ProcessRules.Any(r => r.Pattern == "pathless-tunnel" && r.Enabled));
        }
        finally
        {
            CleanupTempDirectory(root);
        }

        return Task.CompletedTask;
    }

    private static async Task TestFivePageNavigationFlushAndLegacyConfigCompatibility()
    {
        // 1) 验证 SettingsSection 严格 5 页定义与默认页、停留页记忆、OpenLogsSettingsCommand
        var sections = Enum.GetValues<SettingsSection>();
        Assert(sections.SequenceEqual(
        [
            SettingsSection.CampusProtection,
            SettingsSection.VpnApps,
            SettingsSection.MascotAutoHide,
            SettingsSection.GeneralUpdate,
            SettingsSection.Logs
        ]));

        var coordinator = new FakeViewModelCoordinator();
        var model = CreateViewModel(
            coordinator,
            autoSaveDebounce: TimeSpan.FromSeconds(8),
            savedHintDuration: TimeSpan.FromMilliseconds(200));

        Assert(!model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.CampusProtection);

        // 切页自动冲刷尚未到期的防抖修改
        model.OpenSettings(SettingsSection.CampusProtection);
        model.PrimaryCampusSsidsText = "PageSwitch-Flush-WiFi";
        Assert(model.HasPendingAutoSave);

        model.SelectedSettingsSection = SettingsSection.VpnApps;
        await WaitUntilAsync(() => !model.HasPendingAutoSave);
        Assert(model.SelectedSettingsSection == SettingsSection.VpnApps);
        Assert(coordinator.Config.SpecialNetwork.Rules[0].Ssids.SequenceEqual(["PageSwitch-Flush-WiFi"]));

        // OpenOverview 自动冲刷并记忆上次停留页
        model.ExcludedFullscreenProcessesText = "overview-flush-app";
        Assert(model.HasPendingAutoSave);
        model.OpenOverview();
        await WaitUntilAsync(() => !model.HasPendingAutoSave);
        Assert(!model.IsSettingsViewOpen
            && coordinator.Config.AutoHide.ExcludedFullscreenProcesses.SequenceEqual(["overview-flush-app"]));

        model.OpenSettings();
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.VpnApps);

        // OpenLogsSettingsCommand 直达运行日志页，且自动冲刷未完成防抖修改
        model.OpenSettings(SettingsSection.MascotAutoHide);
        model.PollingIntervalSeconds = 7;
        Assert(model.HasPendingAutoSave);
        model.OpenLogsSettingsCommand.Execute(null);
        await WaitUntilAsync(() => !model.HasPendingAutoSave);
        Assert(model.IsSettingsViewOpen && model.SelectedSettingsSection == SettingsSection.Logs
            && coordinator.Config.PollingIntervalMs == 7000);

        // BackToOverviewCommand 自动冲刷并触发返回事件
        var backRequested = 0;
        model.BackToOverviewRequested += () => backRequested++;
        model.PrimaryCampusSsidsText = "BackCmd-Flush-WiFi";
        Assert(model.HasPendingAutoSave);
        model.BackToOverviewCommand.Execute(null);
        await WaitUntilAsync(() => !model.HasPendingAutoSave);
        Assert(backRequested == 1
            && coordinator.Config.SpecialNetwork.Rules[0].Ssids.SequenceEqual(["BackCmd-Flush-WiFi"]));

        // 2) 旧版无新增字段的 config.json 反序列化与 Normalize() 完整向后兼容
        const string legacyJson = """
            {
              "SchemaVersion": 1,
              "ConflictMode": "AutoCloseVpnAndClearProxy",
              "VpnDetectionMode": "TrafficTakeoverOnly",
              "PollingIntervalMs": 3000,
              "DebounceConfirmMs": 360,
              "PlayAlertSound": false,
              "AutoHideOnFullscreen": false,
              "FloatingWindow": {
                "IsVisible": true,
                "Opacity": 0.85
              },
              "SpecialNetwork": {
                "Enabled": true,
                "Rules": [
                  {
                    "Id": "legacy-campus",
                    "Name": "旧版校园网规则",
                    "Enabled": true,
                    "Ssids": ["Legacy-Edu-WiFi"],
                    "CidrSubnets": ["10.88.0.0/16"]
                  }
                ]
              }
            }
            """;

        var legacyConfig = JsonSerializer.Deserialize<AppConfig>(legacyJson, AppConfig.JsonOptions)!;
        legacyConfig.Normalize();

        Assert(legacyConfig.SchemaVersion == 1 && legacyConfig.ThemeMode == AppThemeMode.Dark);
        Assert(legacyConfig.KeepAliveWatchdogEnabled && !legacyConfig.HasCompletedOnboarding && !legacyConfig.PlayAlertSound);
        Assert(legacyConfig.PollingIntervalMs == 3000 && legacyConfig.DebounceConfirmMs == 360);
        Assert(!legacyConfig.AutoHide.HideOnFullscreenOrGame && !legacyConfig.AutoHideOnFullscreen);
        Assert(legacyConfig.AutoHide.EnableCustomBlockList
            && legacyConfig.AutoHide.FullscreenScope == FullscreenHideScope.AnyScreen
            && !legacyConfig.AutoHide.SilenceUrgentAlertsDuringAutoHide);
        Assert(legacyConfig.PreemptiveLock is
        {
            Enabled: true,
            LockWifiEnabled: true,
            LockWiredEnabled: true,
            LockVpnOutboundOnCampus: true,
            LockOnVpnStandby: false,
            SelectedWiredAdapterId: null
        });
        Assert(legacyConfig.Update is
        {
            AutoCheckOnStartup: true,
            IncludePrerelease: false,
            DownloadRouteMode: UpdateDownloadRouteMode.AutoMirrorFallback,
            CustomMirrorPrefix: "",
            SkippedVersion: null
        });
        Assert(legacyConfig.FloatingWindow is
        {
            IsVisible: true,
            Opacity: 0.85,
            MascotScale: 1.0,
            MascotEdgeDockEnabled: true,
            MascotStatusGlowEnabled: true
        });
        Assert(legacyConfig.VpnDetection is { DetectSystemProxy: true, DetectVirtualAdapters: true, DetectProcesses: true });

        var legacyCoordinator = new FakeViewModelCoordinator { Config = legacyConfig };
        var legacyVm = CreateViewModel(legacyCoordinator);
        Assert(!legacyVm.HasPendingAutoSave && legacyVm.SelectedSettingsSection == SettingsSection.CampusProtection);
        Assert(legacyVm.PrimaryCampusSsidsText == "Legacy-Edu-WiFi");
        Assert(legacyVm.PrimaryCampusSummaryText == "当前已生效识别条件：Wi-Fi 名称 1 项 · IP 网段 1 项");
    }
}
