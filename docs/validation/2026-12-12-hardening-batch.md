# Post-Merge Hardening 批验证报告

- 日期：2026-12-12 12:0x–12:5x（Asia/Shanghai）
- 分支：feat/post-merge-hardening（base b25583c → head 8e6be25，6 任务提交）
- 计划：`docs/lightweight-browser-docs/2026-12-12-skiff-hardening-plan.md`（workspace）
- 执行：SDD（flash 实现/评审 ×6，控制器复核证据）+ Task 7 控制器 inline 真机验证（R7）
- 测试构建：`D:\DSH_test\skiff-hardening\Skiff.exe`（drill 版 65,619,240 B 含临时 seam；干净重发布 65,619,136 B 在仓库 publish 目录）

## 1. 全量回归

- `dotnet build Skiff.slnx`：**0 警告 0 错误**（每任务提交后控制器复核）。
- `dotnet test tests/Skiff.Core.Tests`：**320/320 绿** = 258 基线 + 62 新增（T1 GovernanceController 23、T2 DiagnosticsRows 5、T3 ScrollOffsetCache 10、T5 KillGuard/Classifier 16、T6 TheaterCrop 8）。
- 每任务 TDD RED→GREEN 证据在 SDD 工作区 task-N-report.md；每任务评审规格 ✅ 质量 Approved，无 Critical/Important；minors 全部入 ledger 终审分诊。

## 2. 环境发现（重要，后续真机验证必读）

**本机 UAC 已关闭（EnableLUA=0），所有交互进程皆 High IL。WebView2 按文档忽略 elevated 应用的环境变量/注册表旗标**（[浏览器旗标文档](https://learn.microsoft.com/zh-cn/microsoft-edge/webview2/concepts/webview-features-flags)）。实测：
- launch.cmd 的 `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` 无效（变量确实到达进程——SKIFF_LIFECYCLE_TRACE 生效——但 browser 命令行无调试开关）；
- HKCU 注册表旗标键同样无效（已清理）；
- explorer 中介、`runas /trustlevel:0x20000` 均无法降权（UAC 关闭时 SAFER 不降 IL）。

**解法（本次采用）**：文档推荐的"代码内旗标"路径——给测试构建临时加 seam（WebView2Host.CreateOptions 转接该环境变量），发布 drill exe 后**立即用 edit 还原源码，seam 永不入库**（git 树验证干净）。M1 时期 CDP 可用应为当时 harness 非 elevated。后续会话在本机做 CDP drill 一律沿用此 seam 流程。

## 3. 真机 drills（音量全程 0.05；CDP 9222 + UIA）

### 3.1 治理冒烟 — PASS（1 观察项）
- HUD per-tab 归属：活跃标签自身 705.2 MB（renderer 2 个），非全环境聚合 ✓（C1 语义保持）。
- 手动热重启 #1：**Done（manual，13.9s）**；进度 t=31→32 连续、rate 1、vol 0.05、裁剪样式保持 ✓。**观察项 O1**：恢复后 paused=true（重启前在播）；warm 路径本批零改动，疑似站点播放器行为，单次观察，留终审分诊。
- 手动热重启 #2：**AbortedTimeout（manual，30.3s）预热未就绪旧实例保留**，旧实例续播 t=85 ✓（失败保护路径正确）。
- 预热 URL 出现 `&t=31&t=37` 重复参数——**携带清单已知 minor（AppendTimeParameter）真机实证**，非本批引入。
- 诊断 CSV（`D:\DSH_test\hardening-export.csv`，38,706 B）：表头逐字 `at,tabId,pid,kind,privateBytes,event`；Restart 2 行 `restart:Done;reason=manual;ms=13877` / `restart:AbortedTimeout;reason=manual;ms=30318`；LongTask 6 行；进程行 per-tab 归属 + environment 行 ✓ 与 M1 格式一致。
- lifecycle trace（`D:\DSH_test\lifecycle-hardening.txt`）：10s tick 正常、活跃标签 skip:active、无误触发 ✓。

### 3.2 剧场裁剪 — PASS（4/4）
- 开启：style 存在、播放器 getClientRects=1、`.right-container`/`#commentapp` display:none ✓。
- 随导航保持：BV1GJ411x7h7 → BV1tPFQzrEUG 后 style 仍在、播放器可见 ✓。
- **禁用竞态**：导航发起后 1.2s 点关闭，页面完全加载后 style=false、`__skiffCropOff=true`、`__skiffCropInject=undefined`（pending 监听器已移除，无重注入）✓。
- **子帧隔离**：主帧 style=true；跨源 s1.hdslb.com iframe 内 style=false（top-frame guard 生效）✓。

### 3.3 Kill guard — PASS（2/2）
- utility PID 7304：选中 → 结束 → 确认 → 状态行逐字 `已结束 PID 7304；进程列表在下次 10s 采样后更新。`；进程确已退出 ✓（活体复核路径：名称/启动时间/命令行重分类全通过）。
- renderer PID 1816：解释对话框（崩溃恢复说明逐字）、进程存活 ✓。
- PID 复用/陈旧 kind 矩阵由 16 个单测覆盖（guard 10 + 分类器 6），真机不强求。

### 3.4 Scroll restore（R27）— PASS
- MDN 长页（h=5740）instant 滚动至 1500 → 触发 save 后 session.json `scrollY:1500` ✓。
- 优雅关窗（WindowPattern.Close）→ session 保持 1500 ✓。
- WMI 重启 → 恢复标签 **scrollY=1500 精确**、页面 complete ✓。
- **M15 二次重启**：立即再关再启 → 仍 1500 ✓（本次时序下标题变更在 restore 后重臂了 save；竞态未显现，仍属时序相关，minor 保留）。
- **观察项 O2（既有设计间隙，非本批引入）**：纯滚动不触发 TabsChanged → 不触发 debounced save；若用户滚动后无任何标签事件直接关窗，关窗写入用的是上次捕获的缓存值。本 drill 用标题变更触发 save 绕过。候选改进：关窗前短时捕获或 monitor.js 滚动事件节流上报——留终审分诊。

### 3.5 冷重启 scroll — 代码路径已审，未自然触发
- drill 期间两次重启分别走 Done/AbortedTimeout，未出现 ColdRestarted；捕获逻辑（丢弃前 2s 界内捕获、null→0、不阻塞）已按 brief 实现并经评审逐行核对。opportunistic drill 未兑现，如实记录。

## 4. 结论

- 本批 6 任务全部完成并通过任务评审；全量回归 320/320；真机 drills 治理/裁剪/kill/scroll 四大项 PASS。
- 开放观察项：O1（warm 重启后暂停态，单次）、O2（纯滚动不触发 save，既有）、M15 时序竞态（未显现）——均入 ledger 终审分诊，不阻塞。
- 用户会话已恢复 drill 前备份（`D:\DSH_test\session-backup-pre-hardening.json`）；settings 未动；Skiff 实例已优雅关闭。
- drill 工件：`D:\DSH_test\{hardening-export.csv, lifecycle-hardening.txt, skiff-hardening\, cdp-drill.ps1, uia-drill.ps1, session-backup-pre-hardening.json}`。

## 5. 终审与单修复波（2026-12-12 12:5x–13:0x）

- 全分支终审（会话模型，R8）：**With fixes**，无 Critical；3 项合并前必修 + 27 项 minors 分诊（M12 drop，余 carry；O1/O2 入 M2 观察）。
- 修复波 **e697e04**（单提交，7 文件 +49/−27）：
  - I-1：RestoreSession 成功路径 seed `_scrollCache.Update(record.TabId, clamped)`；TabManager.RestoreScrollAsync 成功后 fire TabsChanged 重臂 save（无订阅回环）。
  - I-2：ProcessKillService 两个 Try* reader 改无过滤 catch（fail-safe 拒杀方向）。
  - I-3：活体分类移 Core `ProcessKindClassifier.ByLiveCommandLine(string?)`（空白→null / 无 --type=→Browser / 否则委托），6 个 failing-first 测试；服务私有 helper 删除。
  - 顺带：M13 冷重启捕获传 Log；M16 ScrollCapture doc 补冷重启消费者；M3 线程仿射注释。
- 测试：**326/326 绿**（320+6），build 0 警告 0 错误。
- scoped 复审：**全 ADDRESSED，无新 Critical/Important**。范围外观察：慢页首个 debounced 捕获仍可能先于 restore 捕获 0 覆盖 seed（残留窗口 ≲1s，非本 diff 引入）→ **裁定 park 入 M2 观察（与 O2 同族，彻底修需捕获语义变更：pending scroll 消费前抑制捕获）**。
- **I-1 针对性真机 drill（修复波构建，seam 流程同 §2）— PASS**：
  1. 设置 session scrollY=1500（MDN，标题变更触发 save）→ 优雅关窗保持 1500。
  2. **立即关窗**：启动后 993ms restore 完成即关窗（赶在首个 1s save tick 前）→ session 仍 **1500**（修复前此流程确定性写 0）。
  3. 再启动 → scrollY=1500 精确恢复；restore 后 re-arm save 落盘仍 1500。
- 干净构建重发布（无 seam）：65,619,082 B（13:03:49）；用户会话已恢复备份；Skiff 已优雅关闭；git 树干净。