# 轻舟 Skiff

轻量化高性能浏览器（个人自用，Windows 10/11 x64）。
WebView2 轻壳 + 标签内存治理（M1）；原生剧场模式 libmpv 硬解（M2，待 M0 验证门通过后另立计划）。

## 当前状态

**框架脚手架已就绪，实现未开始。** 恢复工作前必读交接文档（见下方文档地图）。

## 文档地图

仓库内：
- `docs/specs/2026-12-10-lightweight-browser-design.md` — 设计书（已批准）副本
- `docs/validation/` — M0/M1 验证报告（待产出）

工作区根（`C:\Users\MECHREVO\Documents\deepseek-harness\default-workspace`）相对路径：
- `docs/lightweight-browser-docs/2026-12-10-skiff-m0-m1-plan.md` — M0+M1 实施计划（14 任务）
- `docs/lightweight-browser-docs/2026-12-10-skiff-handover.md` — **交接文档（恢复工作入口）**
- `research/lightweight-browser/01-root-cause-and-mitigations.md` — 根因调研
- `research/lightweight-browser/02-engine-landscape.md` — 内核选型调研
- `research/lightweight-browser/03-native-playback-and-prior-art.md` — 原生播放与先例调研

## 布局

```
src/Skiff/            WPF 壳（net10.0-windows）：Services/ Views/ Assets/
src/Skiff.Core/       纯逻辑（net10.0）：Lifecycle/ Memory/ Player/ Restart/ Settings/ Blocking/ Session/ Diagnostics/
tests/Skiff.Core.Tests/  xUnit
```

## 命令

```pwsh
dotnet build          # 解决方案 Skiff.slnx（.NET 10 SDK 新格式）
dotnet test
dotnet run --project src/Skiff
dotnet publish src/Skiff -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

## 硬约束（摘自设计书，全文见 docs/specs/）

- 单一共享 WebView2 环境，UDF=`%LOCALAPPDATA%\Skiff\UDF`；不关站点隔离/沙箱。
- 个人自用：不公开分发、不绕会员鉴权、不碰 DRM。
- 生命周期与 watchdog 默认值见计划 Global Constraints。
