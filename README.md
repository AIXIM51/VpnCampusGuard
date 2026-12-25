# VPN 与专门网络互斥卫士（VpnCampusGuard）

![AI Generated](https://img.shields.io/badge/Code-100%25%20AI--Generated-7C3AED)
![Version](https://img.shields.io/badge/Version-v1.4.1-2563EB)
![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0EA5E9)
![Runtime](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4)
![License](https://img.shields.io/badge/Code%20License-MIT-10B981)
![Assets](https://img.shields.io/badge/Mascot%20Assets-CC%20BY--NC--SA-F59E0B)

> [!IMPORTANT]
> **全 AI 生成声明（100% AI-Generated）**
> 本项目全部源代码、UI 界面、图标资源、单元测试、构建脚本与文档均由 **AI（全流程 AI 代理协作）** 生成与维护。项目涉及管理员权限、系统代理及网卡/WLAN 过滤操作，虽然已内置四重防锁网保险与单元测试，但在生产或校园网环境使用前，请仍自行审阅代码并在受控环境下验证。

本仓库存放 **VPN 与专门网络互斥卫士（`VpnCampusGuard`）** 的完整源码、构建脚本与单元测试。

## 项目概览与核心功能

面向 Windows 10 / 11 的原生桌面（.NET 8 WPF + WinForms Tray + Win32 P/Invoke）专门网络与 VPN / 代理互斥守护软件：

- **单窗口双视图仪表盘与极简设置中心**：主窗口采用单窗口原地双视图切换架构——默认呈现精简「状态总览」单页仪表盘（双状态主卡、动态提醒横幅、当前防线摘要直达、高频快捷操作、默认折叠的高级诊断明细及左下角「设置 / 查看日志」固定入口）；点击「设置」「查看日志」或托盘「打开设置…」即在同窗口原地切入极简化重构后的「设置中心」：左侧精简为 **5 个大白话页面**（`校园网与防护`、`我的 VPN 软件`、`桌宠与免打扰`、`常规与更新`、`运行日志`）并记忆上次停留页，顶部固定醒目「← 返回总览」按钮且支持 `Esc` 键与鼠标侧键快速后退；每页均采用 **首屏极简卡片 + 底部高级选项默认折叠** 布局（零功能删减，兼顾小白开箱即用与进阶细项调优），配备 **全局即改即自动保存** 引擎（彻底取消底栏手动保存按钮与离开/关闭确认弹窗，右上角展示非打扰轻量保存状态，开关/单选/下拉/列表增删立即落盘，文本与滑块防抖合并且失焦、切页、返回总览或退出时自动冲刷落盘，输入全程零光标跳动），并在「我的 VPN 软件」实现 **VPN 软件一处添加、双向同时生效**（添加一次运行中软件或 `.exe` 文件，同时自动纳入连校园网时的 WFP 内核禁联网名单与开 VPN 时的进程监控规则）。标题栏、设置页与托盘均可即时切换深/浅主题；偏好自动写入 `%USERPROFILE%\VpnCampusGuard\config.json` 的 `ThemeMode`（`Dark` / `Light`，旧配置默认深色）。所有运行时配置、普通日志与崩溃日志均收敛于当前用户主目录 `%USERPROFILE%\VpnCampusGuard\`，不污染可执行文件目录，并支持首次启动自动平滑迁移程序同级旧版 `config.json`。
- **独立 5 步大白话交互新手指引**：面向首次使用且尚未配置校园网规则的前台启动用户自动居中弹出（已有规则老用户及 `--minimized` 静默自启不打扰），覆盖双防线原理、校园网自动识别/手动跳转、有线网自动软隔离说明与 VPN 进程补充、3 重防锁死救急说明及开机自启/双主题/大肥鱼小宠物即时开关；支持随时从主面板标题栏「新手引导」或系统托盘「再看一遍新手引导」单实例重开，支持 `Esc` 关闭并持久化 `HasCompletedOnboarding`。
- **右下角常驻迷你状态悬浮窗**：跟随主题的半透明圆角卡片，注入 `WS_EX_TOOLWINDOW` 隐藏于 `Alt+Tab`，支持高 DPI 自适应贴靠与越界自动归位、左键拖拽记忆坐标、鼠标点击穿透锁定（`WS_EX_TRANSPARENT`）、冲突红框闪烁告警及快捷处置按钮。
- **游戏 / 全屏与自定义软件自动屏蔽（免打扰）**：与桌宠模式统一管控，兼容并平滑迁移旧 `AutoHideOnFullscreen` 配置。融合前台全屏矩形检测与 `SHQueryUserNotificationState`（覆盖 D3D/Vulkan 独占全屏游戏、无边框全屏、视频全屏与演示模式），结合 UI 线程 `SetWinEventHook` 前台切窗轻量监听快速响应；支持多屏范围（任意屏幕 / 仅悬浮窗所在屏幕）、自定义隐藏软件名单（逐条可选「运行即隐藏」或「仅前台隐藏」，支持 `*`/`?` 通配符与从运行中软件勾选添加）及全屏排除白名单；隐藏期间同步隐藏悬浮窗/桌宠/气泡/详情卡片并彻底停止动画与轮换定时器（零渲染开销）；默认在需人工处理的严重冲突时突破屏蔽提醒，也可开启「免打扰期间彻底静默」完全不弹窗不响铃，并在托盘提示与主面板总览实时展示免打扰隐藏原因。
- **迷你桌宠模式（全身高清大肥鱼，9 项体验全可配置）**：默认关闭，可在主面板、悬浮窗右键菜单或系统托盘即时切换。内置 11 段统一包围盒与脚底基线对齐的 `180×180` 8-bit 半透明抗锯齿 PNG 精灵图集（`idle`、`drag`、`walk`、`turn`、`head_wave`、`head_happy`、`belly_laugh`、`belly_angry`、`random_bubble`、`random_sleep`、`alert_shock`），采用零新增依赖、零切帧堆分配的 `MascotSpritePlayer` 按需冻结复用播放；待机静帧及隐藏/游戏免打扰/标准卡片模式彻底停表（~0% CPU）。以下 9 项成熟桌宠体验均在「设置中心 → 桌宠与免打扰」（首屏极简卡片与底部高级折叠细项）及桌宠右键「桌宠快捷设置」提供独立即时开关并持久化兼容旧配置：
  1. **屏幕左右贴边半隐藏探头**（`MascotEdgeDockEnabled`）：拖至屏幕左右边缘 `<= 16 DIP` 自动吸附侧倾 `±38°` 藏半身探头，悬停或告警 200ms 探出，移开 3 秒缩回；关闭后保持直立全身常规贴边。
  2. **固定桌宠位置**（`IsPositionLocked`）：开启后普通左键仅触发点击互动防误拖，按住 `Shift + 左键` 仍可临时拖动位置（同步暂停自动走动）。
  3. **桌宠大小与 `Ctrl + 滚轮` 缩放**（`MascotScale` `75%–160%`、`MascotWheelZoomEnabled`）：等比缩放角色、脚底微光、贴边偏移与气泡/卡片锚点，支持设置滑块、一键重置 `100%` 及可选的桌宠上 `Ctrl + 滚轮` 无级缩放。
  4. **拖拽摇摆与任务栏着陆果冻回弹**（`MascotPhysicsFeedbackEnabled`）：拖动切悬空动作、上提 `1.05×`、随水平拖速 `±14°` 柔性摆动（剧烈摇晃松手冒眩晕气泡），靠近任务栏顶边 `<= 26 DIP` 松手磁吸落座并做果冻挤压回弹。
  5. **空闲时沿任务栏慢步溜达**（`MascotTaskbarWalkEnabled`）：栖息任务栏顶边且空闲时每隔 `45~90s` 沿任务栏左右慢步与张望（按方向水平翻转），悬停/告警/锁定即停。
  6. **部位区分互动与「黄金回旋」彩蛋**（`MascotBodyZoneInteractionEnabled`、`MascotGoldenSpinEnabled`）：上半部（`<48%`）摸鱼头播挥手/开心动作与温顺台词，下半部戳肚皮播挠痒/傲娇动作与抗议台词；短时连戳 `>=4` 次或右键菜单可触发 360° 逐圈加速旋转彩蛋（`680ms → 200ms` 阻尼回正）。
  7. **水泡点击音效**（`MascotClickSoundEnabled`）：点击异步播放内存动态合成的 `~55ms` 清脆正弦扫频水泡 PCM WAV，支持 `%USERPROFILE%\VpnCampusGuard\sounds\click.wav` 自定义替换（设置页提供一键打开音效目录），免打扰与贴边缩回态自动静音。
  8. **每满 1 小时冒泡轻提醒休息**（`MascotHourlyCareEnabled`）：连续运行每满 60 分钟在可见且非免打扰/非告警时轻冒 4 秒淡出护眼喝水气泡，错过静默重置不轰炸。
  9. **脚底防线状态微光 & 右键网络快捷项**（`MascotStatusGlowEnabled`、`MascotQuickNetworkMenuEnabled`）：脚底微光随状态切换自然翠绿、事前锁/有线软隔离**冰蓝护盾微光**、暂停琥珀与告警警示红呼吸（关闭时为静态中性淡阴影）；右键顶部可选显示「一键隔离有线网 / 恢复有线网通行」「立即重新扫描」与解锁快捷项。
  - 人物气泡继续支持深/浅双主题 4 档语义色圆点与柔和描边、自适应折行与贴顶翻转；关闭日常气泡仅屏蔽平静态自动冒泡，紧急冲突/熔断/自动处置提醒仍保底提示，支持手动或告警自动展开旁边 326 DIP 详情卡片。
- **系统托盘模块**：GDI+ 代码自绘多色盾牌状态图标，提供主面板入口、「打开设置…」直达入口、深浅主题切换、浮窗显隐/穿透切换、事后兜底策略切换、暂停 10/30/60 分钟与恢复、一键隔离有线网/恢复有线网通行、代理急救清理、一键解除全部网络锁定、免 UAC 计划任务自启、检查更新及退出。
- **双向事前零暴露网络锁定（主防线，默认启用）**：
  - **防开 VPN 时误连校园网（不断网线软隔离与热点自动分流）**：VPN 开启期间提前通过 `netsh wlan` 过滤精确校园网 SSID（自动跳过 `*`/`?` 通配符并提示）；针对物理有线网口采用 **WFP 原生动态会话单接口双栈全协议软隔离（覆盖 ALE 与传输层新旧连接，仅豁免 IPv4 DHCP `UDP 68↔67` 续租）+ IPv4/IPv6 路由跃点 `9999` 降级 + `DnsFlushResolverCache` 刷新 DNS**——插着有线校园网并连手机热点开 VPN 时，无需拔网线、不禁用物理网卡、不掉校园网网页认证登录态，自动将系统与 VPN 流量无感切至无线热点且不误杀 VPN；仅用无线网络开 VPN 时对闲置物理有线口自动预置软隔离防误插网线；仅用普通家用有线网跑 VPN 时不误隔离；同时在主界面快捷区与系统托盘提供 **「一键隔离有线网 / 恢复有线网通行」** 手动开关。硬件级自动识别物理有线以太网卡（单有线网口免勾选开箱即用，仅多有线网口时提供目标下拉框）。
  - **防连校园网时误开 VPN**：校园网在线期间通过 Windows 原生 WFP（Windows Filtering Platform，`fwpuclnt.dll`）**动态会话**在内核 `ALE_AUTH_CONNECT_V4/V6` 层对已记住的已知 VPN 程序下发硬阻断过滤器，IPv4 与 IPv6 出站连接在内核层被直接拒绝；该机制**不依赖 Windows Defender 防火墙的公用/专用/域开关**（即使系统防火墙全部关闭，只要基础过滤引擎 `BFE` 服务运行即生效），规则仅存在于内核内存，离开校园网、暂停监控、一键解锁或退出时立即移除，进程正常退出或被强杀崩溃时由 Windows 内核自动销毁全部规则，永不残留锁死；旧版本遗留的 `netsh advfirewall` 规则会在升级后首次巡检时自动一次性清理。支持后台静默学习与主界面手动勾选/添加 `.exe` 路径（磁盘上已不存在的路径自动跳过，不影响其余路径），并严格拒绝系统关键进程与本软件自身路径；
  - **四重防永久锁网保险**：写前原子账本 `%USERPROFILE%\VpnCampusGuard\network_lock_state.json`（覆盖 Wi-Fi 过滤与有线接口原始 IPv4/IPv6 跃点；WFP 内核动态规则随进程生命周期自动销毁无需落盘，账本同时兼容并自动一次性自愈清理旧版遗留的禁用有线网卡与防火墙规则）、离开触发态/正常退出/异常重启三场景自动还原闭环（含解除隔离后 DNS 刷新与无 VPN 时的系统代理安全恢复）、主界面/浮窗/托盘三端常驻「一键解除全部网络锁定」（含本次会话防回锁抑制）及独立离线管理员脚本 `%USERPROFILE%\VpnCampusGuard\应急解除网络锁定.bat`（内置跃点重置与 `/flushdns`）。
- **事后兜底处置与多维度识别（最后防线，防自激隔离）**：仅当校园网与 VPN 仍同时生效（未被事前锁定拦住）时触发；仅基于真实活动物理网卡匹配 Wi-Fi SSID / 配置文件、IPv4 CIDR 网段、默认网关、DNS 后缀与直连内网探测（绕过系统代理且兼容门户 3xx 响应），严格隔离 TUN / VMware / Hyper-V / WSL / Docker 等虚拟网卡。
- **VPN / 代理三维检测与安全处置**：综合监测系统代理（WinINet + PAC）、活动 VPN 虚拟网卡与进程名单；支持“实际接管流量才算开启”与“进程启动即算开启”双口径；自动关闭时先置 `ProxyEnable=0` 并通过 `wininet.dll` `InternetSetOption(39/37)` 刷新浏览器代理，再精准结束命中进程树；内置 15 秒 3 次复活熔断与不可消除虚拟网卡升级强告警机制。
- **基于 GitHub Releases 的安全在线更新（双形态自动适配）**：内置 4 个纯 HTTPS 国内加速节点并支持自动故障转移，提供「自动选最快（内置国内加速，推荐）」「优先使用内置国内镜像」「仅直连 GitHub 官方」三种线路策略及自定义 HTTPS 加速前缀；支持启动后延迟 10 秒静默检查（静默自启、全屏免打扰或新手引导期间不抢焦点）与主面板/托盘手动检查、正式版/测试版通道切换及跳过指定版本。应用内自动识别当前运行形态并走双通道安全升级：
  - **标准安装版（推荐）**：匹配 `VpnCampusGuard-Setup-win-x64.exe`，强制校验 PE 文件头（`MZ`）与逐字节 SHA-256（优先官方 API `digest` 或官方直连 `SHA256SUMS.txt`，官方不可达时经多独立加速节点交叉核验），停看门狗优雅退出后静默覆盖升级并自动重启新版；
  - **绿色便携版**：匹配 `VpnCampusGuard-Portable-win-x64.zip`，强制校验 ZIP 魔数、Zip-Slip/Zip-Bomb 防护、根目录 `VpnCampusGuard.exe` 合法性与逐字节 SHA-256，停看门狗优雅退出后由外部脚本暂存解压、将旧程序目录备份至 `.update_backup` 并全量覆盖，任一步失败自动回滚旧版并拉起，所有更新缓存收敛于 `%USERPROFILE%\VpnCampusGuard\updates\`。

## 版本号命名与发布规则

### 1. 语义化版本规范（SemVer 2.0）

统一采用 `vMAJOR.MINOR.PATCH` 格式（预发布可选追加 `-alpha.N` / `-beta.N` / `-rc.N`，如 `v1.1.0-beta.1`）：

- **MAJOR（主版本）**：架构级重构、不兼容的 `config.json` 契约变更或重大里程碑升级（递增时 `MINOR`、`PATCH` 归零）。
- **MINOR（次版本）**：向下兼容的新功能新增（如在线更新、桌宠新形态等；递增时 `PATCH` 归零）。
- **PATCH（修订号）**：向下兼容的缺陷修复、体验微调、性能优化与文案/样式修补。

### 2. 单一版本事实来源（Single Source of Truth）

- 唯一版本号源头为 [VpnCampusGuard.csproj](VpnCampusGuard.csproj) 中的 `<VersionPrefix>` 与 `<VersionSuffix>`（`<AssemblyVersion>`、`<FileVersion>`、`<Version>`、`<InformationalVersion>` 均由其自动推导）。
- **严禁在多处代码硬编码版本号**：界面展示、托盘与崩溃日志统一通过 `Contracts/AppVersionInfo.cs`（或程序集元数据）动态读取。
- 每次正式提版须同步对齐 4 处：
  1. `VpnCampusGuard.csproj`（`<VersionPrefix>` / `<VersionSuffix>`）
  2. `dist\app\VpnCampusGuard.exe` 与 `dist\VpnCampusGuard-Setup-win-x64.exe` 文件属性及界面标题栏动态显示
  3. 本 `README.md` 下方「版本记录（Changelog）」
  4. Git Tag 与 GitHub Release Tag（固定 `vX.Y.Z` 格式）

### 3. 产物命名与在线更新兼容性

- 程序主可执行文件名**固定为 `VpnCampusGuard.exe`**，以保障 Windows 计划任务开机自启动（`VpnCampusGuard_AutoStart`）及在线覆盖升级路径稳定不变。
- 对外发布采用标准目录拆分自包含（.NET 8 `win-x64`，无需预装运行时）的双产物方案，GitHub Release 同步上传以下三项文件：
  - **标准安装版（推荐）**：`VpnCampusGuard-Setup-win-x64.exe`（基于 Inno Setup 6，简体中文向导、固定 AppId 覆盖升级保留规则、卸载前自动解除遗留网络锁定并清理开机计划任务、交互卸载询问是否保留 `%USERPROFILE%\VpnCampusGuard` 配置）
  - **绿色便携版**：`VpnCampusGuard-Portable-win-x64.zip`（解压到独立文件夹直接运行 `VpnCampusGuard.exe`，免安装）
  - **校验清单**：`SHA256SUMS.txt`（`build.ps1` 构建结束自动生成标准双空格格式 SHA-256 摘要，供在线更新强校验与用户核对）

### 4. 版本记录（Changelog）

> 倒序记录（最新版本在最上方），分类标注「新增 / 优化 / 修复」。

| 版本号 | 发布日期 | 变更摘要 |
| --- | --- | --- |
| `v1.4.1` | 2026-12-25 | **优化**：面向普通用户极简化重构「设置中心」——左栏从 8 页合并精简为 5 个大白话页面（`校园网与防护`、`我的 VPN 软件`、`桌宠与免打扰`、`常规与更新`、`运行日志`），采用「首屏极简卡片 + 底部高级选项默认折叠」布局，首屏消除晦涩工程术语同时 100% 保留全部高级配置与 9 项桌宠开关。<br>**新增**：全局「即改即自动保存」引擎——移除底部“保存并应用”栏与返回/关窗三选一未保存确认弹窗，开关/单选/下拉/列表增删立即落盘，文本与滑块采用 `400ms` 防抖自动保存并在失焦、切页、返回总览及隐藏托盘时自动冲刷，右上角展示非打扰 `✓ 已自动保存` 提示；确保自动保存期间输入文本光标不跳动，自定义加速地址半截输入仅行内温和提示不清空。<br>**新增**：VPN 软件「一处添加、双向同时生效」——在「我的 VPN 软件」或新手引导第 3 步添加软件时，同步写入连校园网 WFP 内核禁联网已知路径并自动去重补入冲突识别进程规则，无需多页重复添加；新增即改即存防抖/冲刷、防光标跳动、VPN 合一双写与 5 页导航兼容性单元测试（57/57 全通过）。 |
| `v1.4.0` | 2026-12-25 | **新增**：桌宠全面升级为「全身高清无锯齿大肥鱼精灵图集 + 9 项全可配置成熟桌宠体验」——内置 11 段统一包围盒与脚底基线对齐的 `180×180` 8-bit 半透明抗锯齿 PNG 精灵图集（`Assets/Mascot/*.png`，合计 2.47 MB）与零新增依赖、零切帧堆分配的 `MascotSpritePlayer` 播放器；新增并持久化 9 项独立可配置桌宠功能：屏幕左右贴边半隐藏探头（`±38°`）、固定位置（支持 `Shift+左键` 临时拖动）、尺寸滑块（`75%–160%`）与 `Ctrl+滚轮` 缩放、拖拽摇摆（`±14°`）与任务栏着陆果冻回弹、空闲沿任务栏慢步溜达（含转身与水平翻转）、摸鱼头/戳肚皮部位区分互动与连戳「黄金回旋」转圈彩蛋、内存动态合成水泡点击音效（支持 `%USERPROFILE%\VpnCampusGuard\sounds\click.wav` 自定义替换）、每满 1 小时冒泡轻提醒休息、脚底防线状态微光（含事前锁/有线软隔离冰蓝护盾微光）与桌宠右键网络快捷操作。<br>**优化**：「设置中心 → 悬浮窗与桌宠」重构为 3 张清爽分组卡片，全部桌宠设置即时保存且与右键菜单双向同步，未开启桌宠模式时自动置灰提示；待机静帧、隐藏、游戏免打扰与标准卡片模式彻底停表（~0% CPU）；伴生气泡与详情卡片锚点随缩放自适应对齐；新增 7 组精灵图集、配置向后兼容、9 项开关双分支与 WAV 头单元测试（53/53 全通过）。<br>**变更**：移除旧版 6 张表情包 `Assets/Stickers/*.gif`，更新 `Assets/Mascot/NOTICE.txt` 与 `LICENSE` 非商用署名声明（角色 OC「溟月」画师上善无形，源自 `PC2005-cloud/dsh-pet` 与 `MerZlin/dsh-pet-indesktop`，CC BY-NC / CC BY-NC-SA）。 |
| `v1.3.5` | 2026-12-24 | **修复**：修正 `Native/IpHelperNative.cs` 中 `MIB_IPINTERFACE_ROW` 的 `SitePrefixLength`（`144`）与 `Metric`（`148`）字节偏移，彻底解决将链路 MTU（`NlMtu`，`152`）误读为接口跃点导致有线软隔离校验失败并反复回滚的问题。<br>**优化**：为有线接口软隔离与解锁增加按网卡指数退避冷却（`5s → 15s → 30s → 60s`）及详细 Win32 跃点错误诊断，杜绝 `NotifyIpInterfaceChange` 引发的 ~200ms 自激刷屏循环（手动切换、改配置或全解锁时即时清零冷却）；补充 `MIB_IPINTERFACE_ROW` ABI 断言、Loopback 跃点实机读回校验与退避回归测试。 |
| `v1.3.3` | 2026-12-24 | **新增**：基于原生 WFP 动态会话的「不断网线有线软隔离与双网热点自动分流」——按物理有线网卡接口在 `ALE_AUTH_CONNECT/RECV_ACCEPT_V4/V6` 与 `OUTBOUND/INBOUND_TRANSPORT_V4/V6` 层阻断新旧连接与非 DHCP 流量（无视系统防火墙开关），仅放行 IPv4 `UDP 68↔67` DHCP 续租保持网线在线与校园网网页认证不掉线；联动 IPv4/IPv6 路由跃点 `9999` 降级与无痕恢复、写前原子账本、离线急救脚本更新及 `DnsFlushResolverCache` DNS 刷新（`Native/DnsNative.cs`）；新增双网热点自动分流（插有线校园网并连手机热点开 VPN 时自动软隔离有线口、不杀 VPN、不锁 VPN 进程），并在主界面快捷区与系统托盘新增「一键隔离有线网 / 恢复有线网通行」手动开关。<br>**优化**：全面简化有线网口设置、新手引导第 3 步与大肥鱼桌宠提示——移除旧版“禁用物理有线网卡”“拔线即锁口”弹窗状态机与 5 列受管控网卡表格，硬件级自动识别物理有线网卡，单有线口免勾选开箱即用，仅多有线口时展示简洁目标下拉框。<br>**修复**：向后兼容旧版 `config.json` 与 `network_lock_state.json`，老用户升级首次启动自动一次性恢复旧账本遗留的 `admin=disabled` 禁用有线网卡并清理历史残留。 |
| `v1.3.2` | 2026-12-22 | **优化**：连校园网时禁止已知 VPN 联网的底层执行器由 `netsh advfirewall` 防火墙规则升级为 Windows 原生 WFP（`fwpuclnt.dll`）动态会话内核过滤——在 `ALE_AUTH_CONNECT_V4/V6` 层对已知 VPN 程序下发 IPv4/IPv6 硬阻断，不再依赖 Windows Defender 防火墙的公用/专用/域开关（防火墙全部关闭时仍生效，仅需 `BFE` 服务运行）；规则仅存于内核内存，离开校园网、暂停监控、一键解除或退出时立即移除，进程退出或崩溃由系统内核自动销毁，永不残留锁死，且不再为其读写 `network_lock_state.json` 与急救脚本。<br>**新增**：`Native/WfpNative.cs`（动态会话、专属高权重子层、事务保护、`SafeHandle` 句柄管理与原生内存安全释放）；磁盘上已不存在的 VPN 路径自动跳过且不影响其余路径；管理员实机 WFP 内核拦截与恢复联动测试及 x64 结构体布局断言。<br>**修复**：升级后首次巡检自动一次性清理旧版本遗留的 `VpnCampusGuard_BlockVpn_*` 防火墙规则并从账本移除，老用户无历史残留。 |
| `v1.3.1` | 2026-12-22 | **优化**：将独立设置弹窗合并回主窗口内实现「状态总览 ↔ 设置中心」单窗口原地淡入切换（默认 `1000×700`），保留 3 大组 8 分类设置结构与上次浏览分类记忆；左侧导航顶部固定醒目「← 返回总览」按钮，并支持 `Esc` 键与鼠标侧键后退快速返回；返回总览及隐藏到托盘均具备未保存草稿三选防丢保护，托盘、新手引导与子弹窗层级全部统一至主窗口。 |
| `v1.3.0` | 2026-12-22 | **新增**：独立分组「设置」中心窗口（`SettingsWindow`），将全部配置与处置日志重组为 3 大组 8 分类（防护规则 / 偏好设置 / 运行记录）并配备差异化图标与上次浏览分类记忆；新增未保存草稿关闭三选保护（保存并关闭 / 放弃更改并完整回滚 / 取消）。<br>**优化**：主窗口重构为精简「状态总览」单页仪表盘（移除左侧标签栏与底部草稿栏，将 3 张诊断明细表收纳进默认折叠面板，新增防线摘要快捷直达条与左下角「设置 / 查看日志」固定入口）；托盘菜单新增「打开设置…」直达入口，新手引导「去手动填写」直跳设置窗专门网络规则页。<br>**修复**：统一设置窗内各子弹窗与更新弹窗的 `Owner` 层级归属防止落到窗口后方，并收口无边框窗口标题栏绑定消除子弹窗冗余绑定警告。 |
| `v1.2.0` | 2026-12-22 | **新增**：基于 GitHub Releases 的安全在线更新——内置 4 个纯 HTTPS 国内加速节点并支持自动故障转移，提供「自动选最快」「优先国内镜像」「仅官方直连」三种线路与自定义 HTTPS 加速前缀，支持启动后延迟静默检查、主面板/托盘手动检查、正式版/测试版通道与跳过版本；下载全程强制校验 PE/ZIP 文件头、Zip-Slip/Zip-Bomb 安全边界与逐字节 SHA-256（官方 `digest`/`SHA256SUMS.txt` 优先，官方不可达时经多独立镜像交叉核验）。<br>**新增**：标准目录拆分自包含分发与双产物打包体系——提供 Inno Setup 6 简体中文标准安装版（`VpnCampusGuard-Setup-win-x64.exe`，支持覆盖升级保留规则、卸载自动解除残留网络锁并清理计划任务及询问保留配置）与免安装绿色便携版（`VpnCampusGuard-Portable-win-x64.zip`），在线更新自动识别当前运行形态分别走静默覆盖升级或安全备份回滚替换闭环。 |
| `v1.1.0` | 2026-12-22 | **新增**：双向事前零暴露防护——连校园网时自动通过 Windows 防火墙出站规则提前封锁已知 VPN 联网，支持自动静默学习与手动勾选/添加 `.exe` 路径（严格保护系统关键进程与本软件自身），完整纳入写前账本、三场景自动解锁、三端一键急救与离线急救脚本，并同步新增桌宠反向防护气泡台词。<br>**优化**：主面板、系统托盘与新手引导统一改名为「事后兜底处置 / 事后兜底策略」，清晰区分事前主力拦截与事后兜底边界。<br>**修复**：彻底修复「多屏范围」及同页下拉框收起态显示原始记录文本的 Bug，并补齐下拉框禁用态视觉反馈。 |
| `v1.0.0` | 2026-12-22 | **首个正式基线版本**：包含专门网络/VPN 互斥检测与事前零暴露网络锁定（Wi-Fi + 有线 + 四重防锁死保险）、Linear 深浅双主题 GUI、5 步大白话新手引导、无边框透明「大肥鱼」桌宠（6 图轮换 + 人物气泡）、游戏/全屏与自定义软件自动屏蔽免打扰、免 UAC 计划任务自启动、合规进程保活与用户目录数据存储；确立 SemVer 2.0 统一版本管理与标题栏动态版本号展示 |

## 安装、构建与运行

### 1. 安装与使用（两种方式）

- **标准安装版（推荐）**：下载并运行 `VpnCampusGuard-Setup-win-x64.exe`，按简体中文向导完成安装（默认目录 `Program Files\VpnCampusGuard`）。支持后续在应用内一键静默覆盖升级，且在系统控制面板卸载时会自动结束守护进程、执行离线网络解锁脚本、清理计划任务 `VpnCampusGuard_AutoStart` 并询问是否保留个人配置。
- **绿色便携版**：下载 `VpnCampusGuard-Portable-win-x64.zip`，解压至独立文件夹后运行 `VpnCampusGuard.exe` 即可（支持应用内自动备份与目录覆盖更新）。

> 两种形态均内嵌 `.NET 8 win-x64` 运行时，用户无需额外安装 .NET Runtime；首次运行因 `app.manifest` 要求管理员权限将触发 UAC，开启“开机免弹窗自动启动”后将通过计划任务 `VpnCampusGuard_AutoStart` 以 `HighestAvailable` + `--minimized` 静默随系统登录启动。

### 2. 本地源码构建（需 .NET 8 SDK + Inno Setup 6）

```powershell
# 在本目录下执行 Release 编译校验、标准目录拆分自包含发布、绿色 ZIP 打包与 Inno Setup 安装包编译
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

构建完成后自动输出至 `dist\`：`dist\app\`（拆分应用目录）、`dist\VpnCampusGuard-Setup-win-x64.exe`、`dist\VpnCampusGuard-Portable-win-x64.zip` 与 `dist\SHA256SUMS.txt`。

## 目录结构

```text
VpnCampusGuard/
├── .gitignore
├── LICENSE                                    # MIT 源码开源协议及第三方素材非商用说明
├── README.md                                  # 项目说明、全 AI 生成声明与版本规范
├── VpnCampusGuard.csproj                      # .NET 8 Windows WPF + WinForms 工程配置
├── app.manifest                               # requireAdministrator 权限与系统兼容声明
├── build.ps1                                  # 一键编译、目录拆分自包含发布与双产物（Setup + Portable + SHA256SUMS）打包脚本
├── installer/                                 # Inno Setup 6 安装脚本与简体中文向导语言包
│   ├── Languages/ChineseSimplified.isl        # 简体中文向导覆盖包
│   └── VpnCampusGuard.iss                     # 参数化安装、静默覆盖升级与安全卸载清理脚本
├── App.xaml / App.xaml.cs                     # 单实例入口、三层异常兜底、看门狗启动分流与优雅退出
├── Assets/
│   ├── Mascot/                                # 11 张 180×180 8-bit 抗锯齿全身大肥鱼 PNG 精灵图集与 NOTICE.txt
│   └── VpnCampusGuard.ico                     # 7 尺寸（16–256px）Linear 暗黑科技风应用图标
├── Contracts/                                 # 前后端共享契约与配置/状态模型
│   ├── AppConfig.cs
│   ├── AppVersionInfo.cs                      # 单一版本源动态读取与语义化格式化
│   ├── GuardEnums.cs
│   ├── GuardStateSnapshot.cs
│   ├── IGuardCoordinator.cs
│   ├── NetworkInspectionModels.cs
│   └── OnboardingPolicy.cs                    # 新手引导首启弹出纯函数判定
├── Native/                                    # Win32 P/Invoke 封装（WLAN/WinINet/RegNotify/全屏/网卡跃点/DNS/进程树/WFP）
│   ├── DnsNative.cs                           # dnsapi.dll DnsFlushResolverCache 秒级 DNS 缓存刷新
│   ├── FullscreenNative.cs
│   ├── IpHelperNative.cs                      # 硬件物理网卡枚举、链路监听及 IPv4/IPv6 接口跃点原语
│   ├── ProcessPowerNative.cs
│   ├── ProcessTreeNative.cs
│   ├── RegistryNotifyNative.cs
│   ├── UserProfileNative.cs
│   ├── WfpNative.cs                           # fwpuclnt.dll WFP 动态会话：进程出站阻断、单有线口双栈软隔离（豁免 IPv4 DHCP 68↔67）与句柄安全释放
│   ├── WinInetNative.cs
│   └── WlanNative.cs
├── Services/                                  # 检测、处置、持久化、日志、计划任务与合规保活服务
│   ├── AdapterClassifier.cs
│   ├── AppPaths.cs
│   ├── AutoHideEvaluator.cs                   # 游戏/全屏与自定义软件自动屏蔽评估引擎及可见性策略
│   ├── AutoStartTaskService.cs
│   ├── ConfigStore.cs
│   ├── CrashLogger.cs
│   ├── GitHubMirrorCatalog.cs                 # 内置国内 HTTPS 加速节点池、自定义前缀校验与线路队列生成
│   ├── GuardLogger.cs
│   ├── HiddenProcess.cs
│   ├── NetshNetworkLockExecutor.cs            # 静默 netsh WLAN 过滤、接口跃点读写校验、DNS 刷新及旧版残留自愈执行器
│   ├── NetworkLockLedgerStore.cs              # 写前原子锁定账本（含原始跃点）与 UTF-8 无 BOM 离线急救脚本生成
│   ├── PreemptiveNetworkLockService.cs        # 双向事前零暴露网络锁定状态机（Wi-Fi/有线不断线软隔离/WFP 出站阻断/四重保险）
│   ├── ProcessTerminator.cs
│   ├── ProcessWatchdogService.cs
│   ├── RegistryProxyMonitor.cs
│   ├── SemanticVersion.cs                     # SemVer 2.0 版本解析与优先级比较器
│   ├── SpecialNetworkDetector.cs
│   ├── SystemProxyService.cs
│   ├── TextPattern.cs
│   ├── UpdateInstaller.cs                     # 写权限预检、脚本校验引导、原地安全替换回滚与残留清理
│   ├── UpdateService.cs                       # GitHub Releases 多源故障转移检查、流式下载与 SHA-256/PE 强校验
│   ├── VpnDetector.cs
│   └── VpnExecutablePathPolicy.cs             # 已知 VPN 程序路径规范化与系统关键进程保护校验
├── Core/                                      # 守护状态机与并发防抖协调器
│   └── GuardCoordinator.cs
├── Themes/                                    # WPF 双主题与共用控件
│   ├── Tokens.Dark.xaml / Tokens.Light.xaml
│   ├── Controls.xaml
│   └── ThemeManager.cs
├── Tray/                                      # 系统托盘与 GDI+ 多态图标管理
│   ├── TrayIconManager.cs
│   └── TrayMenuRenderer.cs
├── ViewModels/                                # MVVM 视图模型
│   ├── FloatingStatusViewModel.cs
│   ├── MainWindowViewModel.cs                 # 总览/5 页设置共享状态模型与全局串行防抖即改即存引擎
│   ├── MascotInteractionPolicy.cs             # 9 项可配置桌宠交互、贴边、物理摇摆、慢步与微光纯逻辑策略
│   ├── MascotPresentationPolicy.cs            # 桌宠 11 状态萌系大肥鱼台词、4 档语义色与气泡保底策略
│   ├── ObservableObject.cs
│   ├── OnboardingViewModel.cs                 # 独立 5 步大白话新手指引视图模型
│   ├── SettingsAutoSavePolicy.cs              # 即改即存分级防抖分类与校园网识别条件大白话摘要策略
│   ├── UpdateDialogViewModel.cs               # 独立「发现新版本」更新弹窗视图模型
│   └── VpnRuleMergePolicy.cs                  # VPN 软件一处添加双向同时生效（WFP 路径 + 进程规则合一双写）策略
├── Views/                                     # 悬浮窗、单窗口双视图主面板、新手引导与交互选择器弹窗
│   ├── Controls/MascotSpritePlayer.cs         # 零第三方依赖、零切帧堆分配的 PNG 精灵图集播放器与 11 动作目录
│   ├── Controls/MascotClickSound.cs           # 内存动态合成水泡 PCM WAV 音效与自定义 click.wav 校验播放器
│   ├── Controls/FloatingStatusCard.xaml / .cs # 标准卡片与桌宠详情共用视图
│   ├── Controls/SettingsWorkspaceView.xaml / .cs # 内嵌 5 页大白话「设置中心」工作区视图（首屏极简 + 高级默认折叠 + 即改即存轻量提示）
│   ├── FloatingStatusWindow.xaml / .cs / .Mascot.cs # 状态悬浮窗与全身桌宠交互引擎（贴边/物理/漫步/部位/回旋/微光）
│   ├── MascotCompanionWindow.cs                # 桌宠气泡及详情浮层
│   ├── MainWindow.xaml / .cs                  # 单窗口双视图主窗口（默认「状态总览」仪表盘 ↔ 原地切换「设置中心」，切页/返回自动冲刷保存）
│   ├── NetworkCaptureDialog.xaml / .cs
│   ├── OnboardingWindow.xaml / .cs            # 独立居中式 5 步大白话新手指引弹窗
│   ├── ProcessPickerDialog.xaml / .cs
│   └── UpdateDialogWindow.xaml / .cs          # 独立居中式「发现新版本」下载与重启更新弹窗
├── Tests/                                     # 零 NuGet 依赖核心逻辑与防锁死状态机单元测试
│   ├── VpnCampusGuard.Tests.csproj
│   ├── Program.cs
│   ├── MascotFeatureTests.cs                  # 精灵图集、9 项可配置桌宠开关分支、音效 WAV 头与即时偏好单元测试
│   ├── SettingsRefactorTests.cs               # 设置中心即改即存防抖/冲刷、防光标跳动、半截镜像校验、VPN 合一双写与 5 页导航测试
│   └── UpdateTests.cs                         # SemVer、多源故障转移、防投毒强校验与原地替换回滚测试
└── dist/
    ├── app/                                   # 标准目录拆分自包含应用文件（VpnCampusGuard.exe + .NET 8 运行库）
    ├── VpnCampusGuard-Setup-win-x64.exe       # Inno Setup 6 标准安装版（主推）
    ├── VpnCampusGuard-Portable-win-x64.zip    # 免安装绿色便携版压缩包
    └── SHA256SUMS.txt                         # 双产物标准 SHA-256 校验清单
```

## 开源协议与素材署名

- **程序源代码**：采用 [MIT License](LICENSE) 开源（**全 AI 生成**）。
- **大肥鱼全身动画素材（`Assets/Mascot/`）**：角色 OC「溟月」出自画师 **上善无形**，衍生整理自社区开源桌宠仓库 [PC2005-cloud/dsh-pet](https://github.com/PC2005-cloud/dsh-pet) 与 [MerZlin/dsh-pet-indesktop](https://github.com/MerZlin/dsh-pet-indesktop)（`assets/characters/shenshen/videos/`），遵循 **CC BY-NC / CC BY-NC-SA** 非商用协议（**仅限个人非商业使用，须保留署名与来源**），不包含在上述 MIT 源码授权范围内。完整署名与来源链接见 [Assets/Mascot/NOTICE.txt](Assets/Mascot/NOTICE.txt)。
