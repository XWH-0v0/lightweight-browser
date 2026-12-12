# 新窗口→标签页修复 + 高内存流畅度优化 验证报告（2026-12-12）

分支 `feat/new-window-perf`（base 900819a = main）。计划：workspace `docs/lightweight-browser-docs/2026-12-12-skiff-new-window-perf-plan.md`。

## 1. 根因（新窗口问题）

全部 `CoreWebView2`（新标签/重建/热重启收养）均未挂 `NewWindowRequested`。WebView2 对未处理事件的默认行为是弹出**独立顶层窗口**。B 站视频卡片与 UP 主链接均为 `target="_blank"`，每次点击都命中该默认路径 → 窗口越开越多，且弹出窗口不在 Skiff 标签/生命周期治理内。

## 2. 修复与优化内容

| 提交 | 内容 |
|---|---|
| e3e530f | Core `Navigation/NewWindowPolicy`：空白请求 URI 归一为 about:blank（8 测试） |
| 5e07eba | Core `Shell/TabStripDiff`：标签条 Remove/Insert/Move 增量对账（14 测试） |
| 9576b46 | **设计修订**：`LifecyclePolicy` 系统内存压力下隐藏非豁免标签至少升 Frozen（原仅 Frozen→Discarded）；下一 tick 既有规则升 Discarded。豁免（发声/固定/表单/采集/白名单）与激活优先不变。旧钉住测试 `NextState_Memory_Pressure_Does_Not_Shortcut_Non_Frozen_States` 由 5 个新语义测试取代 |
| 9b032b5 | 壳根因修复：`TabManager.AttachControllerEvents` 统一挂 `NewWindowRequested`；deferral + 未导航控制器作 `e.NewWindow`（保留 window.open WindowProxy 语义）；新标签前台激活（用户手势才移焦点）；SDK 顺序契约：document-created 脚本先于 NewWindow、WebResourceRequested 过滤器后于 NewWindow；2s 导航兜底；任何路径 deferral 必 Complete |
| 4872de1 | 壳性能：`RefreshTabStrip` 改增量 diff + INPC 就地更新（原每次 TabsChanged 全量 Clear+重建所有行容器；SPA URL/title 高频变更下多标签明显卡顿）；地址栏/窗口标题判等防抖 |
| 5d488c4 | 探针性能：monitor.js 隐藏文档降频——主视频缓存（免 querySelectorAll/getBoundingClientRect 强制布局）、选择器/表单扫描每 5 tick 一次；音频/采集信号保持 1s（豁免及时性）；player 消息有视频即 1s（属性读免布局，预热就绪不受影响）；缓存未命中每 tick 全扫描；转可见立即 tick |

## 3. 单元测试

`dotnet test tests/Skiff.Core.Tests` → **368/368 通过**（340 基线 + NewWindowPolicy 8 + TabStripDiff 14 + Lifecycle 修订净增 4 + monitor 契约 2）。
`dotnet build Skiff.slnx` → 0 警告 0 错误。

monitor.js 另做 DOM-stub 功能冒烟（bundled Node，脚本存 `D:\DSH_test\skiff-newwindow\monitor-cadence-smoke.js`）：
- 可见：10 tick = 10 次布局扫描（行为不变）；
- 隐藏有缓存：20 tick 仅 4 次选择器/rect/表单扫描（**-80%**），player 消息仍 20 条；
- 隐藏暂停/恢复：audio 信号下一 tick 即上报（豁免及时）；
- 隐藏缓存失效：每 tick 重扫（预热发现播放器无延迟）；
- visibilitychange 转可见立即 tick。
全部断言通过；`node --check` 语法通过。

## 4. 真机 drill（R10：D:\DSH_test\skiff-newwindow，WMI 启动，elevated CDP seam 用后已还原不入库）

实例：publish 单文件 65,634,564 B；launch.cmd 设 `--remote-debugging-port=9222` + `SKIFF_LIFECYCLE_TRACE`。

| # | 操作 | 结果 |
|---|---|---|
| D1 | 首页点击视频卡片（`a[target=_blank]`，CDP 合成 click） | 新标签 `video/BV1TZywz7EvB`（带 spm_id_from 落地参数）；**顶层窗口数恒 1**（EnumWindows）；窗口标题切为视频标题（前台激活）✅ |
| D2 | 视频页点击 UP 主链接 | 新标签 `space.bilibili.com/224267770`；窗口数仍 1；标题切为空间名 ✅ |
| D3 | 首页 `window.open('')` + opener `document.write` | 返回活 WindowProxy，写入后读回 `hello-from-opener`；新 about:blank 标签标题 `skiff-blank` 前台 ✅ |
| D4 | Ctrl+W 关闭 about:blank 标签 | 标签数 4→3，邻位标签（UP 空间）激活，标题/窗口数正常 ✅ |
| D5 | 生命周期 trace | tick tabs=3 正常；隐藏视频页 player 快照持续上报（playerPaused=True volume=0.25，降频后探针契约完好）；关标签 prune 正常 ✅ |

drill 期间曾出现 runner 挂起：根因为 PS 5.1 `ConvertTo-Json` 对 `Get-Content -Raw` 的 PSObject 包装字符串死循环（交接稿 GitHub API 422 注记同源），`[string]` 强转修复；**与浏览器代码无关**。

## 5. 已知边界（裁定入 ledger）

- 预热控制器 adoption 前不挂 NewWindowRequested（隐藏预热页无交互；重复挂接会双开标签）。代价：预热期脚本 window.open 仍会弹一次默认窗口（极罕见）。
- `window.open` 的 WindowFeatures/name 忽略：一律新标签，不支持命名窗口复用与弹窗尺寸（个人自用浏览器无弹窗基础设施）。
- 压力升级阈值沿用 `MemoryPressureFraction=0.15`（LifecycleEngine 常量，本次未动）。

## 6. 终审（fresh reviewer，全分支 900819a..ab5dd7a）

- 复核：build 0 警告 0 错误、368/368、冒烟重跑全过；SDK NewWindow 顺序契约逐字核对通过；Review Focus 五项逐项核查。
- **Finding 1（Important，已修）**：隐藏起始文档首 tick 漏扫表单 → 先报 form:false，压力升级下可能在豁免到达前冻结+丢弃带草稿的恢复标签。修复：`fullScan = !hidden || tickCount === 1 || …`（首 tick 强制全扫描）。TDD：契约测试 + 冒烟场景 B（隐藏起始+预填表单）先 RED 后 GREEN；全量 368/368。
- Minor 延迟（携带清单见 workspace 交接补记）：① rollback re-adopt 重复挂 NewWindowRequested（极罕见路径，一次点击双开标签；建议 ConditionalWeakTable 幂等守卫，顺带修既有 AcceleratorKeyPressed 重复）；② 2s 导航兜底对 about:blank 目标可能抹掉 opener 写入内容（建议 blank 目标跳过兜底）；③ 新窗口失败路径 entry.TheaterCrop 未置空（closed core 无事件，实际无害）。
- 结论：**Safe to merge with fixes** → Important 已修，无 Critical。

## 7. Minors 修复波（用户指示：不留延迟项，2026-12-12 晚）

提交 `fix: final-review minors F2-F4`。测试 **380/380**（368 + OnceGuard 5 + ShouldFallbackNavigate 7），build 0 警告 0 错误。

| 发现 | 修复 | 验证 |
|---|---|---|
| F2 rollback re-adopt 重复挂事件（双开标签/Ctrl+W 双关） | Core `Shell/OnceGuard<TKey>`（CWT 引用同一性守卫，仿 RequestBlocker）；`AttachControllerEvents` 每控制器恰挂一次 | OnceGuard 5 测试 RED→GREEN；真机：点击视频恰开 1 新标签（守卫未误伤正常路径） |
| F3 2s 兜底 Navigate 可抹掉 opener 写入的 about:blank 内容 | Core `NewWindowPolicy.ShouldFallbackNavigate`：blank/空白/已导航目标一律不兜底 | 7 测试 RED→GREEN；真机：window.open('') 写入 4s 后读回 `hello-from-opener` 完好 |
| F4 失败路径 entry.TheaterCrop 未清理 | `ReleaseTheaterCrop` helper，三处 catch（新窗口/初始化/重建）与 DisposeEntry 统一 | 构建 + 全量测试；Dispose 幂等（TheaterCropInjector._disposed） |

回归 drill（同 R10 流程，seam 用后还原）：会话恢复 3 标签正常；点击视频 → 4 标签 1 窗口前台激活；blank 写入存活；Ctrl+W 恰关 1 标签邻位激活。F2 的 rollback 触发路径（Close 抛错+verify 失败）无法真机强制，由守卫单测 + 代码路径审查覆盖。

## 8. 结论

新窗口问题根因修复并真机验证；高内存流畅度三项优化（UI 增量刷新 / 探针降频 / 压力加速回收）落地；终审 Important + 全部 Minors 已修复，测试与冒烟全绿。分支待合并（未 push）。
