# 轻舟（Skiff）——轻量化高性能浏览器设计书

- 日期：2026-12-10
- 状态：待批准（builder 评审完成，已按用户答复修订）
- 工作名：**轻舟 / Skiff**（我的调用，可改；下文以 Skiff 指代）
- 平台：Windows 10/11 x64（用户环境即 Windows + Edge，我的调用）
- 用途定位：**个人自用**，不公开分发（用户已确认）
- 调研依据（同目录）：
  - [01-root-cause-and-mitigations.md](01-root-cause-and-mitigations.md)：根因与现有机制
  - [02-engine-landscape.md](02-engine-landscape.md)：内核/嵌入方案对比
  - [03-native-playback-and-prior-art.md](03-native-playback-and-prior-art.md)：原生播放与先例

---

## 1. 意图与背景（为什么做）

用户在 Edge 上长时间观看 Bilibili 视频时，单标签页内存涨到 ~2GB 后页面逐渐卡顿。调研确认：

1. **2GB 的主体不是视频缓冲**。Chromium 对每条 MSE 流有硬上限（视频 150MiB / 音频 12MiB，自动驱逐旧数据，保护播放位置）。膨胀来自 B 站页面自身：辅助 iframe / Worker 进程只增不减（社区多年实测：每看完一个视频、甚至每次悬停预览都新增不释放的进程）、JS 堆与分离 DOM 累积、页内 ML（智能防遮挡弹幕）常驻负载。
2. **卡顿机制**：存活堆越大，V8 major GC 主线程停顿越长（官方：大堆一次性标记可达数百毫秒）；高分配率 + 弹幕/统计长任务挤掉 idle GC 窗口，形成"越看越卡"正反馈；系统内存压力再叠加换页。
3. **现有浏览器全部绕开了问题标签**：Chrome Memory Saver、Edge 睡眠标签、Chrome 133 冻结、Auto Tab Discard 一律豁免"可见/正在发声"的活跃标签。活跃媒体标签的内存治理是行业空白。
4. **换壳不省内存**：Min/qutebrowser/Falkon/Nyxt 证明内存下限由渲染引擎决定；要数量级降低视频播放内存，必须把解码移出 Web 引擎（mpv 硬解播放约 150–400MB，有界、不随时间增长）。

**意图**：做一个个人自用的 Windows 浏览器，双管齐下——
- 把视频解码移入有界的原生管线（libmpv 硬解），从根本上消除"长播内存增长"；
- 对留在 Web 引擎里的一切（页面 JS/DOM、后台标签）做预算化治理，包括行业空白的"活跃媒体标签保状态热重启"。

**成功的样子**：连续看 4 小时 B 站（1080p+、弹幕开），播放链路内存有界、无单调增长，流畅度不随时间劣化；同时它仍是一个能日常浏览任意网站的通用浏览器。

## 2. 目标 / 非目标 / 反目标

### 目标
- **G1 长播稳定**：原生剧场模式下连续播放 ≥4h，mpv 进程内存有界（≤400MB）且无单调增长；无因内存治理导致的 >1s 可感知中断。
- **G2 通用浏览**：WebView2 承载日常网站（搜索/新闻/文档/GitHub 等），多标签、会话恢复、基本导航体验完整。
- **G3 轻量**：安装包 ≤100MB（自包含壳）；空载（1 空白标签）壳+引擎 ≤600MB 量级（2026-12-12 修订 R31：实测基线 521MB）；后台标签激进回收。
- **G4 个人自用合规姿态**：不公开分发、不绕会员鉴权、不碰 DRM 解密、只复用用户自己的登录态与页面已取到的流；功能画像保持"辅助工具"。
- **G5 优雅降级**：原生链路任何环节失败 → 自动回退页内播放器；DRM 内容 → 引导至系统浏览器（Edge/Chrome）播放，不静默失败。

### 非目标（v1 明确不做）
- 自研渲染引擎；跨平台（仅 Windows x64）。
- Chrome 扩展生态、账号同步、移动端、下载管理器、密码管理器。
- B 站直播的原生播放（直播留在页内播放器；列为远期 M3）。
- 高级/BAS/互动弹幕的原生渲染（ASS 路线不支持；需要时回退页内播放器）。
- DRM 内容（付费课程 cheese、部分版权影视）的原生或 WebView2 播放——WebView2 无 Widevine，这是已接受的硬边界。
- 上传、创作中心等 B 站非消费功能（用网页原样即可）。
- 公开分发与商业化。

### 反目标（技术上做成了也算失败）
- **打扰大于收益**：热重启/换流造成频繁可见卡顿、丢进度、丢设置——比原来的病还难受。
- **破坏站点功能的"省内存"**：强杀 Worker/冻结页面导致播放器坏掉、评论丢失、登录态损坏。
- **变成侵权工具**：绕会员清晰度、解密 DRM、再分发内容——直接落入 B 站已有执法画像（2020 Bili.Uwp、2025 PiliPala、2026-01 bilibili-API-collect 三封律师函）。
- **纸面轻量**：壳很小但运行时仍是无治理的 Chromium 内存曲线。
- **为省内存牺牲安全**：关闭站点隔离/沙箱换 10–13% 内存——不做。

## 3. 约束

| 约束 | 内容 | 来源 |
|---|---|---|
| 引擎能力 | B 站播放 = MSE + DASH（fMP4），必须完整 MSE + H.264/AAC（HEVC/AV1 硬解加分） | 01 §1、02 §1 |
| WebView2 缺口 | 无 Widevine（Feedback #4828 仍 open）；PlayReady 有但 B 站不用 | 02 §3.2 |
| WebView2 内存 API | MemoryUsageTargetLevel（Low≈工作集裁剪、脚本保活）、TrySuspendAsync（≈冻结）、共享 Environment/UDF=共享 browser 进程；官方明确"长运行页面应定期刷新实例" | 02 §3.3 |
| 隐藏实例资源 | canvas/WebGL/GPU 资源不因隐藏自动释放，需应用主动治理（godly-terminal 案例） | 02 §3.6 |
| 取流契约 | playurl 需 WBI 签名 + 浏览器指纹风控（412/-352）；**必须复用真实页面已过风控的结果**，不自建 API 签名管线 | 03 §1 |
| 流地址时效 | URL 120 分钟过期；CDN 校验 Referer/UA/cookie；mpv `--http-header-fields` 逗号分隔；mpv ≥0.42 支持 `\,` 转义（2026-12-11 真机实测修订，见 docs/validation/m0-native-handoff.md §3），仍清洗含逗号/JSON 值 cookie（防御纵深） | 03 §1.1/§2.3 |
| 弹幕 | XML（comment.bilibili.com/{cid}.xml）公开可用；protobuf 新接口需 WBI；ASS 路线丢高级/BAS 弹幕 | 03 §3 |
| 法律 | ToS 字面禁止一切自动化获取；执法画像=公开分发+完整替代+绕会员。个人自用+辅助画像+不绕权益=风险显著降低但非零 | 03 §7 |
| 先例工程坑 | 内嵌 mpv 必须 d3d11 context（AMD+OpenGL 黑屏/内存爆满先例）；音视频双轨同步；进度回写 | 03 §2.2/§4.4 |
| 开发资源 | 个人项目 + AI 代理辅助开发；分期交付，每期独立可用 | 用户语境 |

### 3.1 目标机器环境（本机实测，2026-12-10）

| 项 | 实测值 | 设计含义 |
|---|---|---|
| 系统 | Windows 11 家庭中文版 Build 26200；WebView2 Runtime **158.0.4370.61** 已装 | Evergreen 底座就绪，无需随包分发运行时 |
| 内存 | 32GB（31.7GB） | 预热双实例（+≤500MB 瞬时）与全树 ≤3GB 预算余量充足（2026-12-12 修订 R30：20 标签 Frozen 基线实测 2.58GB）；预热式热重启默认启用 |
| GPU/显示 | NVIDIA GeForce RTX 4070 Laptop（NVDEC 支持 HEVC/AV1 硬解）；主显 2560×1440@180Hz | HEVC/AV1 高清流是可用能力而非加分项；d3d11va 首选；180Hz 下掉帧更易感知，帧率平稳纳入验收 |
| 虚拟显示适配器 | 存在 MuMu Virtual Display Adapter | mpv/WebView2 须选中物理 NVIDIA 适配器（builder 验证项，§10.11） |
| 代理 | 系统代理开启：127.0.0.1:7897，进程 com.vortex.helper（Clash 系）；无代理 TUN 适配器（仅 Tailscale） | WebView2 跟随系统代理；**mpv/FFmpeg 不读系统代理**，需显式策略（§5.2.2） |
| B 站直连 | api.bilibili.com 直连 HTTP 200 / 0.46s；出口=中国浙江杭州移动（IPv6） | mpv 直连默认可行；若页面取流走代理节点则存在出口不一致风险（M0 验证项 4） |

注：WMI AdapterRAM 有 32 位截断（报 4GB），实际 VRAM 以 nvidia-smi 为准。

### 3.2 用户画像（用户确认，2026-12-10）

| 项 | 用户答复 | 设计影响 |
|---|---|---|
| B 站账号 | 已登录，**大会员** | 验收保持 1080P+/高帧率/HDR；原生清晰度切换覆盖全部流（fnval=4048 已含） |
| 内容 | UGC + 番剧都看 | M2 覆盖非 DRM 番剧（pgc playinfo 同契约）；DRM 番剧/影视自动回退（§5.2.6） |
| 高频习惯 | **>2h 长视频、多P连播/自动换集** | 120min URL 到期换流为必做项并进 A1 验收；多P编排高优先级（§5.2.5） |
| 后台听视频 | 非高频（未选） | 发声标签保留行业豁免；隐藏发声标签的增长列为已知缺口（§12） |
| 代理路由 | 不清楚 | 默认直连+可切换跟随系统代理；M0 双路径验证后定默认值（§5.2.2） |
| 日常依赖 | 无特殊站点/扩展依赖 | M1 兼容测试按通用类别覆盖（A7）；不做扩展迁移 |

## 4. 候选路线与选型（Approaches）

### 4.1 三条产品路线（已与用户讨论）

| 路线 | 内容 | 利 | 弊 | 结论 |
|---|---|---|---|---|
| A 智能治理浏览器 | WebView2 轻壳 + 三态标签生命周期 + 活跃媒体标签"保状态热重启" + 剧场裁剪 | 通用、法律风险最低、工程量中等 | 视频内存仍 Chromium 级；热重启秒级中断；治标不治本 | 作为 B 的第一期 |
| **B 混合播放浏览器** | A 的底座 + 视频页拦截已签名流地址 → 内嵌 libmpv 硬解 + ASS 弹幕；网页只管浏览/评论 | 播放内存降一个数量级且不随时间增长；硬解/HDR；先例验证（Biliver/IINA/Stremio-v5） | 工程量最大；高级弹幕缺失；ToS 风险略高（自用降低）；DRM 需回退 | **用户已选，分期实施** |
| C 纯原生客户端 | 自建 API 层 + libmpv + 自绘 UI（Bili.Copilot 模式） | 性能最优 | 不是浏览器；全套 API/风控维护；法律风险最高 | 放弃，仅作技术参考 |

**用户决策**：路线 B，分期实施（第一期=A，第二期=原生剧场模式）；个人自用。

### 4.2 引擎底座选型（我的调用，依据 02 号调研）

**WebView2（Evergreen）**。理由：唯一同时满足"完整 MSE/硬解 + 官方内存管理 API + 系统共享运行时（近零引擎体积）+ 自动安全更新"的底座。落选原因：
- CEF：官方构建无 H.264/AAC，须自建整个 Chromium（~365MB、自维护安全更新）；控制粒度优势对本项目非必需（WebView2 的请求拦截/注入已够用）。
- Electron：空载 200–400MB，与轻量目标冲突。
- Ultralight / Servo：无 MSE，播不了 B 站。Ladybird：无 Windows 版、alpha。WebKit Win 端口：无产品嵌入 API。Qt WebEngine：比 WebView2 重且编解码器需编译开关。
- Tauri：Windows 上就是 WebView2，但 wry 封装对内存治理 API（MemoryUsageTargetLevel/TrySuspend/进程信息）暴露不全，多标签控制器管理受限——不如直接宿主。

### 4.3 壳技术栈（我的调用）

**C# / .NET 10 LTS + WPF**，自包含发布；WebView2 SDK（NuGet）+ libmpv（P/Invoke）。（2026-12-10 修订：原定 .NET 8，因其已于 2026-11 停止支持、本机已装 SDK 10.0.404 与 .NET 10 桌面运行时，改为 .NET 10 LTS。）
- 理由：WebView2 全量 API 一等公民访问（内存治理是本项目的命脉）；libmpv 互操作 trivial；WPF 成熟稳定、开发速度最快（个人+AI 辅助）；Bili.Copilot 已验证 Windows 原生壳+libmpv 路线。
- 代价与对策：自包含安装包 ~70–100MB（仍远小于 Electron）；WPF airspace 问题（原生 HWND 上不能叠 WPF 控件）→ 用"壳自有分栏布局"绕开（见 §5.3），播放控件用 mpv 内置 OSC/uosc，不做 WPF 叠加层。
- 备选（builder 可重议）：WinUI3（更现代但打包/坑多）、Rust+webview2-com（更轻但开发慢）。

## 5. 架构与详细设计

### 5.0 总体结构

```
Skiff.exe（WPF 壳，.NET 10 自包含，单实例）
├─ UI：标签条 / 地址栏 / 设置 / 内存 HUD / 诊断页
├─ WebView2 共享环境（单 UDF：%LOCALAPPDATA%\Skiff\UDF）
│   ├─ 标签1 Controller（活跃）
│   ├─ 标签2 Controller（隐藏→Low→Suspend→Discard）
│   └─ …（全部共享同一 browser 进程组）
├─ 内存治理器（Memory Governor）
│   ├─ 进程记账：renderer/GPU/browser/辅助iframe 进程内存
│   ├─ 预算 + 增长斜率 watchdog
│   └─ 保状态热重启编排（预热→切换→回收）
├─ 原生播放子系统（第二期）
│   ├─ 流提取器：注入脚本读 __playinfo__ / hook playurl 响应
│   ├─ libmpv 宿主：子 HWND，d3d11va 硬解，有界缓存
│   ├─ 弹幕：XML→ASS 转换器（有界弹幕池）
│   └─ 会话同步：进度回写 / URL 到期换流 / 清晰度 / 分P
├─ 回退路由：DRM/失败 → 页内播放器 或 系统浏览器
└─ 请求过滤：轻量广告/追踪拦截（WebResourceRequested，可关）
```

数据流（原生剧场模式）：
```
页面(WebView2, 过风控/登录) ──__playinfo__/playurl响应──▶ 流提取器
        │                                                    │ 已签名URL+Referer+UA+cookie(CookieManager取HttpOnly)
        │ 暂停并隐藏页内video/弹幕                             ▼
        │                                              libmpv(d3d11va, 有界缓存)
        │◀── 进度回写(页面上下文fetch官方心跳) ── 会话同步 ◀──┘
        └─ 评论区/推荐照常（页面JS内存由治理器看管）      弹幕XML→ASS→mpv字幕轨
```

### 5.1 第一期（M1）：轻壳 + 内存治理

#### 5.1.1 浏览器基础
- 多标签 WPF 壳：标签条、地址栏、前进/后退/刷新、书签（简单 JSON）、会话恢复（URL+固定标签）、单实例互斥、快捷键（Ctrl+T/W/L、F11、Shift+Esc 任务管理器、Ctrl+Shift+M 切换原生模式）。
- 所有标签共享一个 `CoreWebView2Environment`（同 UDF 同 options）→ 单 browser 进程组；禁止为省事开多环境。
- 下载用 WebView2 默认下载处理；DevTools 可开（诊断用）。
- 轻量请求拦截： curated 追踪/广告域名黑名单（不碰 bilibili/hdslb 播放链路），默认开、可关。

#### 5.1.2 三态标签生命周期（后台治理）
状态机（每标签）：
```
Active ──隐藏≥5min──▶ Low（MemoryUsageTargetLevel=Low）
Low ──隐藏≥30min 且无声且无表单──▶ Frozen（TrySuspendAsync）
Frozen ──隐藏≥2h 或 系统内存压力──▶ Discarded（销毁Controller，留URL/滚动快照）
任意态 ──用户激活──▶ Active（Low/Frozen:Resume；Discarded:重建+重载+恢复滚动）
```
- 豁免（对齐行业实践）：活跃标签、正在发声（含停止后 60s 保护）、固定标签、表单输入中（注入脚本检测）、WebRTC 采集中、用户白名单。
- 系统内存压力：GlobalMemoryStatusEx 轮询 + 阈值（可用内存 <15% 时提前触发 Discard）。
- 隐藏即通知页面释放重资源（注入脚本：暂停非必要 canvas/动画——保守，仅剧场模式启用，避免破坏站点）。
- 所有阈值可配置；每标签状态与内存在 HUD 可见。

#### 5.1.3 活跃媒体标签治理（核心创新）
**进程记账**：用 WebView2 进程信息 API（如 `GetProcessExtendedInfosAsync`，以安装 SDK 实际为准）拿 renderer/GPU/browser PID 及关联 frame；回退方案：枚举 browser 进程子进程 + 命令行 `--type=renderer` 匹配。对每 PID 用 `GetProcessMemoryInfo`（PrivateUsage/WorkingSet）采样（10s 周期）。按"标签→frame→进程"归属聚合出每标签内存（含其辅助 iframe/worker 进程）。

**预算与斜率 watchdog**（针对含播放中 video 的活跃标签）：
- 软预算默认 800MB、硬预算 1.2GB（可配）；
- 斜率触发：连续 10 分钟净增 >150MB 且视频在播 → 提前安排重启（不等撞预算）；
- 重启最小间隔 10 分钟（防抖）；系统可用内存 <10% 时推迟预热、走冷重启降级路径。

**保状态热重启**（预热式，目标中断 ≤2s）：
1. **捕获**（注入脚本）：URL、`video.currentTime`、`playbackRate`、`volume/muted`、全屏态、分P索引。清晰度/弹幕设置依赖站点自身 localStorage 持久化（bpx 播放器 profile；builder 验证键名），不重复造轮子。
2. **预热**：后台新建同 URL Controller，URL 追加 `?t=<秒>`（B 站支持时间戳参数；builder 验证，不支持则加载后脚本 seek）。等待就绪：`video.readyState≥3` 且 currentTime 接近目标、缓冲 ≥10s。
3. **切换**：新 Controller 置顶显示、恢复倍速/音量/全屏；旧 Controller 隐藏→Dispose（泄漏的 worker/辅助 iframe/JS 堆/GPU 资源随进程销毁一次清零）。
4. **校验与回退**：切换后 5s 内确认在播且位置正确；失败则切回旧实例（若尚未 Dispose）或冷重启重建，并无打扰提示。预热超时（30s）放弃本轮，下轮再试。
- 过渡期双实例内存暂时翻倍：记账器把预热实例计入临时预算；这是"用短时内存换零泄漏"的明确取舍。
- 全屏中重启：新实例恢复全屏态后再切换，避免窗口闪烁。
- 用户可一键暂停治理（"勿扰"）；诊断页记录每次重启的触发原因/耗时/恢复结果。

**辅助旋钮**：
- `AdditionalBrowserArguments` 暴露 `--mse-video-buffer-size-limit-mb` / `--mse-audio-buffer-size-limit-mb`（默认不改动官方值；seek 回退多的用户可调低）。
- 剧场裁剪模式（纯 Web 侧）：注入 CSS 隐藏推荐/侧栏/评论，只留播放器——减 DOM 负载，注意力友好；不替代原生模式。

#### 5.1.4 可视化与诊断
- 标签内存 HUD（每标签 MB + 生命周期态）。
- Shift+Esc 任务管理器页：进程级内存表（browser/renderer/GPU/辅助 iframe），可手动结束/重启。
- 诊断页：每标签内存时间线、注入 PerformanceObserver 的 longtask 统计、重启事件日志；导出 CSV（验收测量用）。

### 5.2 第二期（M2）：原生剧场模式（VOD）

#### 5.2.1 流提取（复用页面风控通道，不自建 API 管线）
- 触发：`bilibili.com/video/*`、非 DRM 番剧 `bangumi/*`（playinfo 含 drm 字段则走回退）。
- 主通道：document-created 注入脚本——读初始 `window.__playinfo__`；hook `fetch`/`XMLHttpRequest` 捕获后续 `x/player/wbi/playurl`（含 pgc）响应 JSON（清晰度切换/换P时页面自己会重新请求）。缓存最新 playinfo，经 WebMessage 上报壳。
- 备通道：`WebResourceRequested` 过滤 playurl URL 读响应体（与主通道互为校验；以实际 SDK 能力为准）。
- 提取内容：`data.dash.video[]/audio[]`（URL、codecid、qn、带宽）、`data.dash.flac/dolby`（可选）、drm 标志。**不做 WBI 签名、不伪造指纹、不独立调 playurl**——一切流地址都是页面自己合法取到的。
- cookie：`CoreWebView2.CookieManager.GetCookiesAsync`（能拿 HttpOnly 的 SESSDATA）；UA 用 WebView2 实际 UA；Referer 固定 `https://www.bilibili.com`。
- 失败判定：playinfo 缺失/`v_voucher`/风控码 → 原生模式本轮放弃，页内播放器兜底 + 提示。

#### 5.2.2 libmpv 宿主
- 集成：libmpv-2.dll P/Invoke；`--wid=<子HWND>` 渲染进壳自有视频区；**强制 `--gpu-context=d3d11 --vo=gpu`（或 gpu-next）+ `--hwdec=d3d11va`**（AMD/OpenGL 先例坑）；硬解失败链 d3d11va→auto→no。
- 有界内存配置（默认，2026-12-11 真机实测修订）：`--cache=yes --demuxer-max-bytes=32MiB --demuxer-max-back-bytes=8MiB`（实测平台 ≈377MB 达 ≤400MB；原 96/32 实测 ≈460MB、48/16 ≈405MB 均超，见 m0-native-handoff.md §7）；`--no-config` 隔离用户 mpv 配置。
- **TLS trust store（2026-12-11 实测新增）**：mpv libcurl 组件无默认 CA bundle，直连报证书验证失败；须提供 `--tls-ca-file=<CA bundle>`（或改 schannel 后端），**不得默认关闭 TLS 验证**。
- 音视频双轨：视频 URL 为主流，`--audio-file=<音频URL>`（或 audio-add）；切换清晰度=取同 qn 的另一编码/码率 URL → `loadfile replace` + seek 续播。
- HTTP 头转交：Referer/UA/cookie 经 `http-header-fields`；**cookie 清洗**：丢弃含逗号/JSON 值的非必需 cookie（如 bmg_af_sc），保留鉴权必需集（**最小集实测={SESSDATA, buvid3}**，2026-12-11；5 项集亦过；缺 UA 得 403）；头字段值去换行。
- **代理策略**（评审补充，本机实测见 §3.1）：mpv/FFmpeg 不读 Windows 系统代理设置。默认**直连** B 站 CDN（实测直连可用）；设置提供"跟随系统代理"开关——开启时向 mpv 宿主注入 `http_proxy`/`https_proxy` 环境变量（https 必须走环境变量，mpv `--http-proxy` 对 https 无效）。若页面（WebView2 跟随系统代理）经代理节点取流而 mpv 直连，出口 IP 不一致可能触发 CDN 拒绝/风控——M0 验证两条路径后确定默认值。
- 播放控件：mpv 内置 OSC（或 uosc）承担进度/音量/倍速，避免 WPF airspace 叠加问题；壳侧另提供清晰度/弹幕开关/模式切换按钮（在视频区外的 WPF 栏）。
- 进程隔离可选：libmpv 默认在壳进程内；若稳定性需要，M2 后期可改独立播放进程+IPC（builder 权衡，先 in-proc）。

#### 5.2.3 剧场布局（绕开双渲染体系几何同步）
**我的调用：原生模式只在壳自有分栏布局中生效，不做"页面内任意位置覆盖"。**
```
┌────────────────────────────┬──────────────┐
│  视频区 = mpv 子HWND        │  Web 区       │
│  (16:9, 可拖比例)           │  同一URL页面  │
│                            │  注入CSS隐藏  │
│                            │  原播放器/弹幕 │
│                            │  评论/推荐照常 │
├────────────────────────────┴──────────────┤
│ 壳控制栏：清晰度/弹幕/原生开关/内存HUD       │
└───────────────────────────────────────────┘
```
- Web 区页面：注入脚本 `video.pause()` + 隐藏播放器与弹幕层（停掉页内解码与弹幕渲染，页面 JS 仍在跑评论/心跳）；其内存由 M1 治理器看管（此时增长已大幅放缓）。
- 可选"纯净模式"：Web 区整个 Discard（只留壳+mpv），退出时按 URL+t 重建——内存最省，评论不可见，用户自选。
- 全屏：mpv HWND 独占显示器，Web 区隐藏；退出恢复分栏。
- 滚动/resize 无需跨体系同步：两个区域各自独立滚动，几何由壳布局固定。

#### 5.2.4 弹幕（ASS 路线）
- 获取：注入脚本在页面上下文 fetch `comment.bilibili.com/{cid}.xml`（公开接口、带页面 cookie；长视频分片拉取 protobuf 为备选）。
- 转换：XML→ASS 转换器（C# 实现，参考 danmaku2ass/biliass 公开算法：滚动/顶/底、颜色、字号、速度、防重叠轨道分配）；**有界弹幕池**（上限可配，默认同屏 ≤200 条、总量裁剪），防密集弹幕内存膨胀。
- 渲染：ASS 作为 mpv 字幕轨（libass 随视频管线渲染，近零额外内存）；样式（透明度/占屏/字号/速度）走 mpv sub 选项实时可调。
- 明确缺失：高级/BAS/互动弹幕、智能防遮挡蒙版——需要时一键回退页内播放器（原生开关）。
- 直播弹幕（WebSocket）不在 M2 范围。

#### 5.2.5 会话同步
- **进度回写**：壳以 mpv `time-pos` 为准，周期（60s）+ 退出/换集时，经注入脚本在**页面上下文**调官方历史心跳（参数从页面自身网络流量观察获得，builder 落实；不硬编码第三方文档）——与页面自己做的事一致，用户自己的会话。
- **URL 到期**（120min）： issuance 计时；~100min 时经页面重新取流（触发播放器刷新或页面上下文重放 playurl 请求）拿新 URL → `loadfile replace` + seek 续播（一次 <1s 的换流，安排在缓冲充足时）。<2h 的视频无感。
- **清晰度切换**：playinfo（fnval=4048）已含全部流 → 壳 UI 选择 → 直接换 URL，无需新请求。
- **分P/选集/自动连播**（用户高频场景，M2 优先实现并进 A1 验收）：注入脚本监听 URL/cid 变化与页面播放器事件 → 重新提取 → mpv 换流；页面导航（用户点推荐）→ 壳捕获导航 → 新视频重新走提取流程。
- **退出恢复**：记录最后位置；下次打开同视频默认续播（B 站自身也有历史续播，二者取页面行为优先）。

#### 5.2.6 回退路由（G5）
| 情形 | 行为 |
|---|---|
| DRM 内容（cheese/版权影视，playinfo 带 drm 字段） | 不提取；横幅说明"该内容需 DRM，WebView2 不支持"，一键在系统 Edge/Chrome 打开（携带当前 URL） |
| 提取失败/风控 voucher/格式缺失 | 本轮自动回退页内播放器 + 无打扰提示；下个视频再试 |
| mpv 播放错误（解码/网络/403） | 重试一次（刷新 URL）→ 仍败则回退页内播放器 |
| 用户关闭原生模式 | 纯 Web 模式（M1 治理全量生效） |
| B 站改版导致契约失效 | 特征检测（playinfo 结构校验）失败即回退，不崩溃；诊断页报告契约版本 |

### 5.3 第三期（M3，远期可选）
直播原生播放（FLV/HLS + WebSocket 弹幕 OSD）、HDR/杜比直通打磨、超分/补帧 shader、每站点规则编辑器、设置导入导出。不在本期承诺。

## 6. 内存预算（量化目标）

| 场景 | 目标 | 说明 |
|---|---|---|
| 空载（1 空白标签） | 壳+引擎 ≤600MB 量级（R31 修订） | 实测 521MB：WPF 壳 + WebView2 browser/gpu/utility/renderer 基线 |
| 原生剧场模式看 1080p+ | mpv ≤400MB（有界）；Web 区 renderer ≤500MB（治理下）；全进程树典型 ≤1GB | 对比 Edge 单标签 2GB+ 且持续增长 |
| 纯 Web 模式看视频 | renderer 锯齿 ≤900MB 峰值（软预算 800 触发预热重启） | 泄漏被周期性清零 |
| 20 标签（15 隐藏 30min） | 隐藏标签全部 Low/Frozen/Discarded；全树 ≤3GB（R30 修订） | 默认 2h Discard 下 30min 为 Frozen（suspend 不释放 private bytes）；实测 2.58GB |
| 热重启过渡 | 双实例瞬时 +≤500MB，持续 ≤30s | 预热代价，明确取舍 |

**核心不变量：任何长时间播放场景下，内存曲线必须有界（锯齿或平台），不允许单调增长。**

## 7. 验收标准（可测量，诊断页+CSV 导出支撑）

- **A1 长播（原生模式）**：连续 4h B 站 1080P+（大会员流，弹幕开，含一次清晰度切换、一次 >2h 长视频到期换流、一次多P/自动换集切换——均为用户高频场景）：mpv PrivateUsage ≤400MB 且线性回归斜率 <5MB/h；治理导致的可感知中断 ≤1s/次、4h 内 ≤2 次；mpv frame-drop 计数增速后 1h 不高于前 1h 的 2 倍；Web 区 longtask 时长同样不劣化 >2 倍。
- **A2 热重启（纯 Web 模式）**：触发重启后切换中断 ≤2s；进度恢复误差 ±2s；倍速/音量/全屏恢复；清晰度/弹幕设置经站点 localStorage 保持；失败自动回退且无数据丢失。
- **A3 后台治理**：20 混合标签、15 隐藏 30min 后全部降级；激活恢复 ≤3s（Discard 重载）；发声/表单/固定标签零误伤。
- **A4 DRM 路由**：cheese/版权影视正确识别并引导系统浏览器，无崩溃、无静默失败。
- **A5 降级韧性**：人为破坏 playinfo 契约（模拟改版）→ 自动回退页内播放，诊断页可见原因。
- **A6 轻量**：安装包 ≤100MB；冷启动到首帧 ≤3s；空载内存达标（§6）。
- **A7 日常浏览**：主流网站（搜索/新闻/GitHub/文档/邮箱）功能正常，登录态持久。

## 8. 风险与对策

| 风险 | 等级 | 对策 |
|---|---|---|
| B 站前端改版（playinfo/播放器结构） | 高（必然发生） | 特征检测+自动回退；提取契约版本化；主/备双通道；诊断页报警 |
| 风控升级波及本壳 | 中 | 只用真实引擎+真实 cookie+页面自取流；不独立调 API；弹幕 XML 低频；行为频率拟人 |
| mpv Windows 工程坑（AMD/OpenGL、header 逗号、双轨同步） | 中 | 强制 d3d11；cookie 清洗；先例坑清单（03 §2.3）进 M0 验证 |
| WebView2 进程记账 API 不全 | 中 | 子进程枚举+命令行匹配回退；ETW 备选 |
| 热重启状态恢复失败 | 中 | 捕获校验通过才重启；预热失败即放弃；冷重启兜底；最小间隔防抖 |
| URL 120min 到期换流打断 | 低 | 100min 预取+缓冲充足时换流；<1s |
| 代理出口不一致（页面走节点、mpv 直连） | 中 | 默认直连+可切换"跟随系统代理"（环境变量注入）；M0 双路径验证（§3.1 实测直连可用） |
| 法律风险 | 低（自用）但非零 | 不公开分发、不绕会员、不碰 DRM、辅助画像；设计书明示 ToS 现实 |
| WPF airspace/双 HWND 集成 | 中 | 壳自有分栏布局（不做页面内覆盖）；mpv OSC 承担播放控件 |
| 范围蔓延 | 中 | 分期硬边界；直播/扩展生态/跨平台明确出局 |
| libmpv 许可（GPL） | 低（自用无义务） | 优先 LGPL 构建；若未来分发需合规（设计已留降级空间） |

## 9. 里程碑

- **M0 降险验证（先于正式开发，~数天）**：
  1. WPF+WebView2 打开 B 站、登录、播放；进程记账原型跑通；
  2. DevTools 手工取 `__playinfo__` → 外部 mpv 带 Referer/UA/cookie 播放成功（验证转交契约与 cookie 最小集）；
  3. 预热式热重启原型：B 站视频 `?t=` 续播 + 设置保持验证。
  4. 代理路径验证：对比页面取流出口与 mpv 直连出口；直连播放成功且无 403/风控 → 默认直连，否则默认"跟随系统代理"（§5.2.2）。
  四项全过 → 进入 M1；任一不过 → 回设计书修订（可能降级为纯 A 路线）。
- **M1 第一期**：§5.1 全部。验收 A2/A3/A6/A7。估算 2–4 周（AI 辅助，粗略）。
- **M2 第二期**：§5.2 全部。验收 A1/A4/A5。估算 3–6 周（粗略）。
- **M3 远期**：§5.3，届时另议。

## 10. 留给 builder 的决策（无需回问用户）

1. WebView2 SDK 具体 API 名与版本核对（进程信息、MemoryUsageTargetLevel、TrySuspend、CookieManager、WebResourceRequested 响应体读取能力）。
2. `?t=` 参数与 bpx localStorage 设置键的实测验证；不支持时的 seek/设置恢复脚本。
3. XML→ASS 转换器：找可复用 C# 实现 vs 自写（算法公开）。
4. libmpv Windows 构建来源（LGPL 优先）与 P/Invoke 封装细节；in-proc vs 独立播放进程。
5. cookie 最小必需集实测；header 清洗实现。
6. 历史心跳端点与参数：从页面真实流量观察获得。
7. 预热就绪判定启发式（readyState/缓冲秒数/时间容差）与预算参数在用户真机上的调优。
8. WPF 双 HWND 布局实现细节（HwndHost vs Win32 子窗口、DPI/多显示器）。
9. 命名/图标/品牌（工作名 Skiff 可改）。
10. M0/M1/M2 内部的实现顺序与测试策略（计划阶段细化）。
11. 多显示适配器环境下 mpv/WebView2 的物理 GPU 选择（本机存在 MuMu 虚拟显示适配器）；nvidia-smi 核实 VRAM。

## 11. 决策记录

| 决策 | 谁 | 内容 |
|---|---|---|
| 路线 B 分期实施 | 用户 | 第一期纯 Web 治理，第二期原生剧场模式 |
| 个人自用 | 用户 | 不公开分发；功能边界按辅助画像 |
| 账号/内容/习惯画像 | 用户 | 大会员；UGC+番剧；>2h 长视频与多P连播高频；无特殊站点依赖；代理路由不清楚（默认直连+M0 验证） |
| Windows 10/11 x64 | 我的调用 | 用户环境即 Windows |
| WebView2 Evergreen 底座 | 我的调用 | §4.2 选型依据 |
| C#/.NET 10 LTS WPF 自包含壳 | 我的调用 | §4.3；原定 .NET 8，2026-12-10 因 EOL 与本机 SDK 10 修订为 .NET 10；builder 可重议 |
| 原生模式仅壳自有分栏布局 | 我的调用 | 绕开 airspace 与几何同步 |
| ASS 弹幕路线 | 我的调用 | 成本最低；高级弹幕回退页内 |
| 默认预算 800MB/1.2GB、斜率 150MB/10min | 我的调用 | 真机调优 |
| 保留站点隔离/沙箱 | 我的调用 | 不为内存牺牲安全 |
| M2 仅 VOD，直播出局 | 我的调用 | 控制范围 |
| 工作名 轻舟/Skiff | 我的调用 | 可改 |

## 12. 已知缺口（诚实清单）

- DRM 内容（课程/部分版权影视）在本浏览器内播不了 → 系统浏览器兜底。
- 原生模式无高级/BAS/互动弹幕、无智能防遮挡蒙版 → 页内播放器兜底。
- 直播暂用页内播放器（M3 再议）。
- B 站改版可能让原生模式阶段性失效（自动回退，不会比 Edge 更差）。
- 个人自用定位下 ToS 风险非零（字面条款禁止自动化获取）；本设计以"真实页面+用户会话+辅助渲染"最小化画像，但不构成豁免。
- 后台听视频（隐藏但发声）标签的内存增长不在治理范围（行业豁免，用户确认非高频）；将来若需要，可扩展 watchdog 或以原生模式覆盖（mpv 继续播、页面可丢弃）。
- 2GB 的精确构成尚无本地 heap snapshot 实测（调研未查清项）；M0 顺带补测，用于校准预算默认值。

---

## 附：关键来源（详见三份调研笔记）

- Chromium MSE 限额与驱逐：`media/base/demuxer_memory_limit.h`、`media/filters/source_buffer_stream.cc`（main，2026-12-10 抓取）；https://developer.chrome.com/blog/quotaexceedederror
- 活跃标签豁免：https://developer.chrome.com/blog/memory-and-energy-saver-mode ；https://support.microsoft.com/en-us/edge/learn-about-performance-features-in-microsoft-edge ；Chromium `tab_lifecycle_unit.cc`
- V8 大堆停顿：https://v8.dev/blog/concurrent-marking
- WebView2 内存 API 与官方"定期刷新"建议：https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/performance ；进程模型：…/concepts/process-model ；Widevine 缺口：https://github.com/MicrosoftEdge/WebView2Feedback/issues/4828
- 社区泄漏实测：V2EX t/749467（2021）；百分论坛 tid=15828（2025，Worker 只增不减）；360 社区 thread-16184078（2026，单标签 2GB+）
- 混合先例：https://github.com/Q3dlaXpoaQ/Biliver ；https://github.com/akiirui/mpv-handler ；https://github.com/Zaarrg/stremio-community-v5 ；https://iina.io
- 原生壳先例：https://github.com/Richasy/Bili.Copilot （WinUI3+libmpv+Win2D 弹幕，活跃至 2026-11）
- mpv 硬解/有界缓存：https://mpv.io/manual/stable/ （--hwdec、--demuxer-max-bytes）
- 法律执法记录：Bili.Uwp wiki（2020）、PiliPala 报道（2025）、https://github.com/SocialSisterYi/bilibili-API-collect 归档声明（2026-01）
