# 全屏承接 + 高内存流畅度二批 验证报告（2026-12-12 晚）

分支 `feat/fullscreen-smoothness`（base main=0b8cc5a=v0.4.0）。起因：用户报 v0.4.0 三问题（全屏似网页全屏／release 乱码／多P 3x 全屏卡顿）。

## 1. Release 乱码（已修）

根因：宿主机 shell 为 **Windows PowerShell 5.1**，无 BOM UTF-8 脚本中的中文字面量按 ANSI(GBK) 误读 → release `name` 乱码（body 因显式 `-Encoding UTF8` 读取而正常）。PATCH releases/479491651 以 UTF-8 文件读入的名称修复，API 回读确认。教训入交接：drill/发布脚本一律 ASCII 字面量或显式 UTF-8 读取（与旧稿 GitHub API 422 注记同源）。

## 2. 全屏似网页全屏（根因修复）

根因：壳从未订阅 `CoreWebView2.ContainsFullScreenElementChanged`；WebView2 运行时对**无宿主订阅**的 requestFullscreen 拒绝授权（实测旧版即使 navigator.userActivation.isActive=true 仍 `TypeError: not granted`），站点遂回退网页全屏 → 两按钮效果相同。

修复（MainWindow + TabManager）：
- TabManager 每控制器订阅 `ContainsFullScreenElementChanged` → `FullScreenChanged(tabId, contains)` 事件。
- 进入：捕获 WindowState/Style/ResizeMode/RestoreBounds → 400ms 后隐藏三 chrome Border + WindowStyle.None + 监视器物理矩形换算 DIP 全覆盖（含任务栏）。延迟适配避免与运行时全屏过渡竞态。
- 退出（ESC/站点退出/切标签/关标签/热重启 reconcile）：精确还原 chrome 与窗口几何；最大化态分支只动 chrome（见限制）。
- F11 在内容全屏期间 no-op；TabsChanged 统一 reconcile（切走退出、关闭/丢弃/重启还原、切入已全屏文档收养）。
- 1s 守卫：进入后文档未全屏则自动还原 + 气泡提示（最大化态竞态兜底，不卡死 chrome 隐藏态）。

真机验证（OS 真鼠标点击，R10 流程）：
| 项 | 结果 |
|---|---|
| 普通态点全屏 | fullscreenElement=bpx-player-container，innerW/H=2048×1152 全监视器，chrome 隐藏、任务栏覆盖（截图 fs-on.png）✅ |
| ESC | 元素退出 + 窗口几何精确还原（424,152,1624,952）✅ |
| F11 期间 | no-op，全屏保持 ✅ |
| Ctrl+W 关全屏标签 | 邻位激活 + chrome/几何还原 ✅ |
| 最大化态进入 | 运行时可能中止授权（WPF 最大化异步布局与过渡竞态）→ 守卫自动还原+提示；**已知限制** |

**测量陷阱（重要，入交接）**：CDP `Input.dispatchMouseEvent` 合成输入**不进入浏览器侧手势状态**，fullscreen 授权检查拒绝；必须 OS 真鼠标/键盘输入（click-element-os.ps1：CDP 取 rect + static 宿主 HWND 原点 + DPI 换算 + mouse_event）。此前多轮"被拒"为测量伪影。另：UIA 全树 FindAll 会冻住 UI 线程/渲染进程（测量干扰），禁用；空标题 HwndWrapper 窗口为 WPF ToolTip 弹层（无害）。

## 3. 多P 3x 全屏卡顿（根因定位 +  Skiff 侧叠加成本移除）

**基线（v0.4.0，30 分钟，BV1tPFQzrEUG 自动连播 3x 网页全屏，60 采样）**：parts 10→46（36 次切集），**35 个 >1s 渲染主线程 gap，峰值 3525ms**；每集固定 ~150ms + ~2.7–3.5s 两个 longtask（PerformanceObserver attribution=window，切集后 ~1–3s 出现）；JS heap 集内 196→910MB 振荡、切集重置；WebView2 树 WS 2.27–3.2GB。结论：**每集冻结主体是站点播放器同文档重构**（弹幕/评论/MSE 重置）的主线程成本，3x 放大；非网络、非 Skiff 回归（可见播放路径探针与 v0.3.0 逐字相同）。

**Skiff 侧叠加成本（本批移除）**：探针原先在**可见播放页**也每秒强制布局（selectMainVideo 的 getBoundingClientRect + form 的 getClientRects/getComputedStyle），与站点重构块叠加。monitor v3：主视频缓存复用到可见页（缓存失效即重扫，预热不受影响）、布局扫描每 5 tick、form 扫描仅在「可见且无播放主视频」保持 1s（表单豁免及时性）、音频/采集 1s 不变、首 tick 全扫描不变。契约测试 + DOM-stub 冒烟（含可见播放/可见非播放/隐藏/隐藏起始四场景）全绿。

**修复版对照（真全屏 3x，15 分钟，30 采样，7 标签实例）**：parts 10→28，19 个 >1s gap、峰值 3162ms——站点重构块仍在（量级略降），证实主体为站点成本；Skiff 侧强制布局已移除。WS 5.5–5.9GB 因实例 7 标签（基线 3–4），不可直接比内存。

**治理说明**：用户 settings `doNotDisturb:true` 完全暂停 watchdog 重启（文档化语义，尊重不改）；heap 累积无自动回收。建议用户按需关 DND 或接受站点成本；M2 原生播放器为长期解。

## 4. 测试与构建

- `dotnet test tests/Skiff.Core.Tests` **380/380**；`dotnet build Skiff.slnx` 0 警告 0 错误。
- monitor 冒烟：D:\DSH_test\skiff-newwindow\monitor-cadence-smoke.js 全断言通过。
- 基线/对照原始数据：D:\DSH_test\skiff-newwindow\playback-baseline-v040.{csv,jsonl}、playback-fixed.{csv,jsonl}。

## 5. 已知限制

- 最大化窗口进入内容全屏可能被运行时中止 → 守卫还原+提示；普通窗口态完整支持。
- 每集 ~2.5s 站点重构冻结无法从壳消除（站点 JS 成本）；Skiff 侧叠加已移除。
- 内容全屏期间标签条隐藏，切标签需先 ESC（与 Chrome 鼠标流一致；Ctrl+Tab 快捷键本就不存在）。
