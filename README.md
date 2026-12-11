# 轻舟 Skiff

个人自用 Windows 轻量浏览器（Win10/11 x64）：**WebView2 轻壳 + 标签内存治理**。
当前版本 **v0.1.0（M1 里程碑）**：三态标签生命周期、状态保持热重启、per-tab 内存归属与诊断、请求拦截、设置 UI、自包含单文件发布（62.57MB / 冷启动 0.88s）。
M2（libmpv 原生剧场 / ASS 弹幕 / 流提取）另行计划。

## 安装与运行

- 下载 [Releases](https://github.com/XWH-0v0/lightweight-browser/releases) 中的 `Skiff-0.1.0-win-x64.exe`（自包含 .NET 10；需系统已装 **WebView2 Evergreen Runtime**，Win10/11 一般自带），双击运行。
- 校验和见 release 附件 `SHA256SUMS.txt`。
- 数据目录：`%LOCALAPPDATA%\Skiff\`（UDF / session / settings / bookmarks）。

## 功能（M1）

- **生命周期**：Active / Low / Frozen / Discarded；发声、可见表单输入、固定、白名单、采集豁免；阈值全可配置。
- **热重启**：增长 watchdog（软/硬预算 + 斜率 + 10min 防抖 + 系统内存守卫 + 勿扰）→ 预热式状态保持重启（进度/倍速/音量/静音保持），失败自动回退保旧实例。
- **内存可见性**：标签→frame→进程归属聚合（共享进程全量计入带 `*`）；HUD 徽章；任务管理器 **Shift+Esc**；诊断时间线/事件日志/CSV 导出。
- **拦截**：curated 广告/追踪黑名单（含 iframe），B 站白名单结构性优先，开关 live 生效。
- **设置**：阈值/预算/白名单/拦截/勿扰/MSE 缓冲旋钮/剧场裁剪/固定；原子写盘 + 校验 + 恢复默认。
- 会话/书签持久、单实例、F11 全屏。

## 构建（.NET 10 SDK）

```pwsh
dotnet build Skiff.slnx                 # 仅 src（壳 + 纯 Core）
dotnet run --project src/Skiff
dotnet publish src/Skiff -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

单元测试（258 cases）与 M0 真机验证脚本按个人机器约定**保留在本地、不入 GitHub**（见下"仓库范围"）。本地跑测试：`dotnet test tests/Skiff.Core.Tests`。

## 仓库范围

GitHub 上只保留**项目本体 + 解释性文档**：

```
src/Skiff/          WPF 壳（net10.0-windows）：Services/ Views/ Assets/monitor.js
src/Skiff.Core/     纯逻辑（net10.0）：Lifecycle/ Memory/ Player/ Restart/ Settings/ Blocking/ Session/ Diagnostics/ Theater/ Bookmarks/
docs/specs/         设计书（已批准 + 修订）副本
docs/validation/    M0/M1 真机验证与验收报告
```

本地另有（.gitignore 排除）：`tests/Skiff.Core.Tests/`（xUnit）、`scripts/m0/mpv-handoff.ps1`（M0 转交验证脚本，机器特定路径）。

## 文档地图

- 设计书：`docs/specs/2026-12-10-lightweight-browser-design.md`
- 验证/验收：`docs/validation/m0-gate.md`、`m1-acceptance.md` 等
- 工作区（不在本仓库）：`docs/lightweight-browser-docs/2026-12-10-skiff-m0-m1-plan.md`（14 任务计划）、`2026-12-10-skiff-handover.md` 与 `2026-12-12-skiff-progress-handover.md`（**恢复工作入口**）、`2026-12-12-skiff-v0.1.0-release-notes.md`

## 硬约束（摘自设计书）

- 单一共享 WebView2 环境，UDF=`%LOCALAPPDATA%\Skiff\UDF`；不关站点隔离/沙箱。
- 个人自用：不公开分发、不绕会员鉴权、不碰 DRM；ToS 风险自负。
- 生命周期/watchdog 默认值与预算修订（R30 树 ≤3GB、R31 空载 ≤600MB）见设计书与验收报告。