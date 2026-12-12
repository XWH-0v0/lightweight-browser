# 进度条 + 最大化全屏修复 验证报告（2026-12-12 深夜）

分支 `feat/progress-bar-maxfs`（base main=cfd3dff=v0.4.1）。两件事：Chrome 式加载进度条（设计经用户批准）；最大化态全屏失效根因修复（用户复报，不再作为限制保留）。

## 1. Chrome 式加载进度条

- Core 纯函数 `Shell/LoadProgressModel.Compute(started, completed, now)`：起步跳变 0.1 → 渐近 creep（τ=2.5s，上限 0.8，加载中永不到 1）→ 完成后 250ms 冲满 → 300ms 淡出 → 隐藏；陈旧 completed（≤start）忽略；7 个单测（单调性/范围/重启/淡出中点等）。
- TabManager：`NavigationStarting/Completed` 记录每标签时间戳 + `LoadingChanged` 事件 + `GetLoadTimes`；SPA 同文档导航不触发（与 Chrome 一致）；discard 清空时间戳。
- MainWindow：airspace 禁止叠层 → **常驻 3px 透明行**（显示/隐藏不引起页面跳动）+ 左对齐 Accent 画刷 Border（亮 #1A73E8 / 暗 #8AB4F8，主题自动跟随）；30ms timer 只刷变化帧（空闲不 invalidate layout）；切标签立即刷新；关窗停 timer。
- 真机 drill（截图像素扫描）：导航期 y=164-165 行 accent run 543px(≈21%) → 2011px(≈79% creep cap) → 完成后无 run（淡出隐藏）✅。

## 2. 最大化态全屏失效（根因修复）

**根因（trace 实证）**：v0.4.1 在 `ContainsFullScreenElementChanged` 回调内**同步**隐藏 chrome → 父窗口立即 resize → 与运行时全屏过渡竞态；最大化态下 WPF 最大化布局还会异步重断言工作区几何，过渡被取消、事件甚至不触发（站点回退网页全屏）。普通态因无最大化异步重断言而幸存。

**修复**：
- chrome/几何适配**延迟 400ms**（等运行时过渡 settle）再应用；
- 主窗口消息钩子 `WM_WINDOWPOSCHANGED`：若 WPF 仍 Maximized 且活动文档已含全屏元素（运行时自行移动宿主窗口的情形）→ 同步解除 WPF 最大化停止对抗（`hook-unmaximize` trace 行）；
- 几何分支按**应用时**窗口状态判定（hook 可能已解除最大化）；`_contentGeometryFull` 标志区分 exit 还原路径；
- 最大化态稳定覆盖工作区（任务栏可见，文档化偏差）；普通态整屏覆盖含任务栏；
- 1s 守卫兜底不变；`FullScreenTrace`（env `SKIFF_FULLSCREEN_TRACE` 门控，仿 LifecycleTrace）留库供续作诊断。

**真机验证（OS 真鼠标，fs-trace 佐证）**：
| 项 | 结果 |
|---|---|
| 最大化点全屏 | event contains=True → enter(captured=Maximized) → geometry maximized-chrome-only → guard contains=True **存活**；视频铺满工作区 ✅ |
| 最大化 ESC | 还原 maximized + chrome（zoomed=True）✅ |
| 普通态点全屏/ESC | normal-full 整屏覆盖 / 精确还原（前序 trace + probe）✅ |

**drill 陷阱（入交接）**：click helper 的 `ShowWindow(h, SW_RESTORE)` 会把最大化窗口还原致坐标失效——仅 IsIconic 时才 restore；此前多轮"最大化失败"含此伪影。UIA control view 不含无名 Border（进度条验证改截图像素扫描）。

## 3. 测试与构建

- `dotnet test tests/Skiff.Core.Tests` **387/387**（380 + LoadProgressModel 7）；build 0 警告 0 错误。
- 工件：D:\DSH_test\skiff-newwindow\{prog-1..3.png,scan-progress.py,progress-shots.ps1,btn-diag.js,fs-trace.txt}。

## 4. 已知限制

- 最大化态全屏覆盖工作区（任务栏可见）；普通态整屏。
- 每集 ~2.5s 站点重构冻结（站点成本，见前批报告）；DND 语义不变。
