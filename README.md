# 轻舟 Skiff

个人自用 Windows 轻量浏览器（Win10/11 x64）：**WebView2 轻壳 + 标签内存治理**。
当前版本 **v0.4.3（最大化态真全屏补完）**：最大化窗口下播放器全屏同样覆盖含任务栏的整屏（WM_WINDOWPOSCHANGING 监视器矩形覆盖，不做 WindowState 转换），ESC 精确还原最大化；普通态整屏不变。承 v0.4.2：Chrome 式加载进度条；v0.4.1：真全屏宿主承接、探针可见页降频；v0.4.0：新窗口→新标签、标签条增量刷新、内存压力加速回收；Chrome 式外壳 + 明/暗/跟随系统主题；三态标签生命周期、状态保持热重启、per-tab 内存归属与诊断、请求拦截、设置 UI、自包含单文件发布。
M2（libmpv 原生剧场 / ASS 弹幕 / 流提取）另行计划。

## 安装与运行

- 下载 [Releases](https://github.com/XWH-0v0/lightweight-browser/releases) 中的 `Skiff-0.4.3-win-x64.exe`（自包含 .NET 10；需系统已装 **WebView2 Evergreen Runtime**，Win10/11 一般自带），双击运行。
- 校验和见 release 附件 `SHA256SUMS.txt`。
- 数据目录：`%LOCALAPPDATA%\Skiff\`（UDF / session / settings / bookmarks）；旧版配置直接兼容。

## 功能

- **加载进度条（v0.4.2）**：Chrome 式曲线（纯 Core 模型：跳变→渐近 creep 80%→完成 250ms 冲满→300ms 淡出）；常驻 3px 行不引起页面跳动；每标签独立、切标签跟随；SPA 同文档导航不触发；Accent 主题色自动跟随明暗。
- **最大化全屏修复（v0.4.2/v0.4.3）**：chrome/几何适配延迟至运行时全屏过渡 settle；v0.4.3 起最大化态经 `WM_WINDOWPOSCHANGING` 钩子强制监视器矩形（含任务栏）实现真全屏，不做 WindowState 转换避免 WPF 异步还原级联中止授权；ESC 精确还原最大化/原窗口几何；普通态整屏含任务栏。
- **真全屏宿主承接（v0.4.1）**：订阅 `ContainsFullScreenElementChanged`（无订阅时运行时拒绝网页全屏请求）；进入隐藏 chrome 并覆盖含任务栏的整屏，ESC/切标签/关标签精确还原窗口几何；F11 不冲突；进入被运行时中止时守卫自动还原并提示。
- **探针可见页降频（v0.4.1）**：主视频缓存复用到可见播放页，布局扫描每 5 tick；表单扫描仅在可见且无播放主视频时保持 1s；音频/采集豁免信号 1s 不变。
- **新窗口→新标签（v0.4.0）**：`target=_blank` 与 `window.open` 统一开为本窗口新标签并前台激活；保留 `window.open` 返回句柄语义（opener 可写入）；新标签纳入生命周期治理。
- **高内存流畅度（v0.4.0）**：标签条增量 diff 刷新（SPA 高频变更不再全量重建行容器）；隐藏标签探针降频（布局扫描 -80%，音频豁免保持 1s）；系统内存压力下隐藏非豁免标签加速冻结/回收。
- **Chrome 式外壳（v0.3.0）**：圆角标签条（休眠标签淡化、发声喇叭、固定/裁剪图标、标签右键菜单）、后退/前进/刷新图标、胶囊地址栏、收藏星标、⋮ 菜单（热重启/任务管理器/诊断/设置/主题/退出）、自动隐藏消息气泡。
- **明 / 暗 / 跟随系统主题（v0.3.0）**：手写 Light/Dark 资源字典，零新依赖；跟随 Windows 应用主题免重启切换；菜单与设置双入口活体联动；主题持久化。暗色下 WebView2 宿主背景与原生标题栏同步（无白闪）。
- **生命周期**：Active / Low / Frozen / Discarded；发声、可见表单输入、固定、白名单、采集豁免；阈值全可配置。
- **热重启**：增长 watchdog（软/硬预算 + 斜率 + 10min 防抖 + 系统内存守卫 + 勿扰）→ 预热式状态保持重启（进度/倍速/音量/静音保持），失败自动回退保旧实例。
- **内存可见性**：标签→frame→进程归属聚合（共享进程全量计入带 `*`）；标签 tooltip 内存数字；任务管理器 **Shift+Esc**；诊断窗口活体内存摘要/重启进度 + 时间线/事件日志/CSV 导出。
- **会话滚动恢复（v0.2.0）**：重启回到原滚动位置；捕获失败不清缓存；冷重启保持滚动。
- **杀前复核（v0.2.0）**：任务管理器结束辅助进程前活体复核身份/类型，PID 复用与浏览器主进程拒杀。
- **拦截**：curated 广告/追踪黑名单（含 iframe），B 站白名单结构性优先，开关 live 生效。
- **设置**：阈值/预算/白名单/拦截/勿扰/MSE 缓冲/外观主题；原子写盘 + 校验 + 恢复默认。剧场裁剪/固定经标签右键菜单。
- 会话/书签持久、单实例、F11 全屏、全部快捷键（Ctrl+T/W/L/D、F5、Alt+←/→、Shift+Esc）。

## 构建（.NET 10 SDK）

```pwsh
dotnet build Skiff.slnx                 # 仅 src（壳 + 纯 Core）
dotnet run --project src/Skiff
dotnet publish src/Skiff -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

单元测试（**380 cases**）与 M0 真机验证脚本按个人机器约定**保留在本地、不入 GitHub**（见下"仓库范围"）。本地跑测试：`dotnet test tests/Skiff.Core.Tests`。

## 仓库范围

GitHub 上只保留**项目本体 + 解释性文档**：

```
src/Skiff/          WPF 壳（net10.0-windows）：Services/ Views/ Themes/ Assets/monitor.js
src/Skiff.Core/     纯逻辑（net10.0）：Lifecycle/ Memory/ Player/ Restart/ Settings/ Blocking/ Session/ Diagnostics/ Theater/ Bookmarks/ Navigation/ Shell/
docs/specs/         设计书（已批准 + 修订）副本
docs/validation/    M0/M1 真机验证与验收 + hardening/UI 主题化/新窗口与性能验证报告
```

本地另有（.gitignore 排除）：`tests/Skiff.Core.Tests/`（xUnit）、`scripts/m0/mpv-handoff.ps1`（M0 转交验证脚本，机器特定路径）。

## 文档地图

- 设计书：`docs/specs/2026-12-10-lightweight-browser-design.md`、`docs/specs/2026-12-12-skiff-ui-theme-design.md`
- 验证/验收：`docs/validation/m0-gate.md`、`m1-acceptance.md`、`2026-12-12-hardening-batch.md`、`2026-12-12-ui-theme.md`、`2026-12-12-new-window-perf.md`、`2026-12-12-fullscreen-smoothness.md`、`2026-12-12-progress-bar-maxfs.md`
- 工作区（不在本仓库）：`docs/lightweight-browser-docs/` 下 m0-m1 / hardening / ui-theme / new-window-perf 计划与交接、`2026-12-12-skiff-progress-handover.md`（**恢复工作入口**；审计修正稿见 `fixed/`）、v0.1.0–v0.4.3 release notes

## 硬约束（摘自设计书）

- 单一共享 WebView2 环境，UDF=`%LOCALAPPDATA%\Skiff\UDF`；不关站点隔离/沙箱。
- 个人自用：不公开分发、不绕会员鉴权、不碰 DRM；ToS 风险自负。
- 生命周期/watchdog 默认值与预算修订（R30 树 ≤3GB、R31 空载 ≤600MB）见设计书与验收报告。