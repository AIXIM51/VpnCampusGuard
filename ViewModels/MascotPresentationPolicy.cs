namespace VpnCampusGuard.ViewModels;

public enum MascotVisualState
{
    CampusProtected, PreemptiveLocked, WiredSoftIsolated, AutoHandling, AutoResolved,
    ConflictAlert, EscalatedAlert, Paused, Idle, VpnNoConflict, CampusFirewallLocked
}

public enum MascotBubbleTone { Safe, Locked, Paused, Alert }

public sealed record MascotPresentation(MascotBubbleTone Tone, string? Automatic, string Hover, IReadOnlyList<string> Poke);

/// <summary>集中管理桌宠状态顺序、定稿文案、语义色和提示开关。</summary>
public static class MascotPresentationPolicy
{
    private static readonly IReadOnlyList<string> CampusPokes = ["校园网稳稳的，本鱼在站岗呢~", "咕噜~ 放心用校园网，有鱼守着！"];
    private static readonly IReadOnlyList<string> LockedPokes = ["校园网门本鱼锁得死死的，VPN 随便用~", "放心游吧，不会偷偷连回校园网的，咕噜！"];
    private static readonly IReadOnlyList<string> SoftIsolatedPokes = ["网线不用拔，本鱼已经把流量稳稳切到热点啦~", "有线校园网稳稳保着网页登录，安心用热点吧，咕噜！"];
    private static readonly IReadOnlyList<string> IdlePokes = ["咕噜~ 一切正常，本鱼在角落安静呆着呢", "风平浪静，有情况本鱼再喊你~"];
    private static readonly IReadOnlyList<string> PausedPokes = ["本鱼摸鱼休息中，需要时再叫我~"];
    private static readonly IReadOnlyList<string> EggPokes = ["别戳鱼肚皮啦，本鱼一直在认真看网呢！", "再戳本鱼就要翻身躺平吐泡泡啦，咕噜~"];

    public static MascotVisualState Resolve(bool paused, bool escalated, bool conflict,
        bool autoHandling, bool autoResolved, bool preemptiveLocked, bool campusProtected, bool vpnActive,
        bool campusFirewallLocked = false, bool wiredSoftIsolated = false) =>
        paused ? MascotVisualState.Paused : escalated ? MascotVisualState.EscalatedAlert : conflict ? MascotVisualState.ConflictAlert :
        autoHandling ? MascotVisualState.AutoHandling :
        autoResolved ? MascotVisualState.AutoResolved :
        wiredSoftIsolated ? MascotVisualState.WiredSoftIsolated :
        preemptiveLocked ? MascotVisualState.PreemptiveLocked :
        campusFirewallLocked && campusProtected && !vpnActive ? MascotVisualState.CampusFirewallLocked :
        campusProtected ? MascotVisualState.CampusProtected : vpnActive ? MascotVisualState.VpnNoConflict : MascotVisualState.Idle;

    public static MascotPresentation Get(MascotVisualState state, string? pauseBadge = null) => state switch
    {
        MascotVisualState.CampusProtected => new(MascotBubbleTone.Safe, "连上校园网啦，本鱼帮你安心看着，咕噜~", "校园网受保护 · 没开 VPN", CampusPokes),
        MascotVisualState.PreemptiveLocked => new(MascotBubbleTone.Locked, "校园网门锁死啦，安心用 VPN 吧，咕噜~", "校园网已提前上锁 · VPN 安全运行中", LockedPokes),
        MascotVisualState.CampusFirewallLocked => new(MascotBubbleTone.Locked,
            "连上校园网啦，已知 VPN 也提前禁网守好啦，咕噜~", "校园网受保护 · 已提前禁止已知 VPN 联网",
            ["校园网在线，已知 VPN 都被本鱼挡在门外啦~", "放心用校园网吧，误点 VPN 也不会漏流量，咕噜！"]),
        MascotVisualState.WiredSoftIsolated => new(MascotBubbleTone.Locked,
            "有线校园网已软隔离，网页登录不断线，放心走热点用 VPN 吧，咕噜~", "有线网已软隔离 · 热点分流保护中", SoftIsolatedPokes),
        MascotVisualState.AutoHandling => new(MascotBubbleTone.Alert, "抓到冲突啦！本鱼正在火速拔线处理…", "发现冲突 · 本鱼正在处理中", ["别急别急，本鱼正在帮你把冲突按下去…"]),
        MascotVisualState.AutoResolved => new(MascotBubbleTone.Safe, "搞定！本鱼刚把冲突的 VPN 关掉啦，咕噜~", "刚自动处理完一次冲突", ["刚才差点撞车，已经被本鱼安全拦下啦！"]),
        MascotVisualState.ConflictAlert => new(MascotBubbleTone.Alert, "校园网和 VPN 撞车啦！快点本鱼处理！", "发现网络冲突 · 快点本鱼处理", ["两边同时开着呢，快点本鱼关掉 VPN 或先暂停！"]),
        MascotVisualState.EscalatedAlert => new(MascotBubbleTone.Alert, "本鱼按不住这个 VPN 啦，快手动点一下！", "自动处理受阻 · 请手动处理", ["它一直在复活，鱼鳍按不住啦，快手动关一下！"]),
        MascotVisualState.Paused => pauseBadge is { Length: > 0 }
            ? new(MascotBubbleTone.Paused, "本鱼先摸会儿鱼，有事随时叫我，咕噜~", $"摸鱼暂停中 · 还剩 {pauseBadge}", [$"摸鱼休息中，还剩 {pauseBadge} 继续站岗~"])
            : new(MascotBubbleTone.Paused, "本鱼先摸会儿鱼，有事随时叫我，咕噜~", "本鱼摸鱼暂停中", PausedPokes),
        MascotVisualState.VpnNoConflict => new(MascotBubbleTone.Safe, null, "VPN 运行中 · 本鱼盯着呢，没冲突", ["VPN 开着呢，本鱼帮你盯紧啦，目前没冲突"]),
        _ => new(MascotBubbleTone.Safe, null, "本鱼安静值班中 · 当前无冲突", IdlePokes)
    };

    public static bool ShouldAutoBubble(MascotVisualState state, bool bubbleEnabled) =>
        state is MascotVisualState.ConflictAlert or MascotVisualState.EscalatedAlert or MascotVisualState.AutoHandling
        || bubbleEnabled && Get(state).Automatic is not null;

    public static bool ShouldBubbleOnTransition(MascotVisualState? previous, MascotVisualState current, long previousIncident, long incident,
        bool bubbleEnabled) => ShouldAutoBubble(current, bubbleEnabled)
            && (previous != current || incident > 0 && incident != previousIncident);

    public static IReadOnlyList<string> FrequentPokes => EggPokes;
}
