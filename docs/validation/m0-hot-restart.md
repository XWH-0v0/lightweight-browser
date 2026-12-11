# M0-3 状态捕获与热重启原型验证报告

- 日期：2026-12-11（attempt-1 21:18；fix f59967d；attempt-2 21:42–21:45，Asia/Shanghai）
- 构建：attempt-1 = f3094b8；attempt-2 = f59967d（prewarm 离屏可见修复 + RestartHistory 持久化）
- 用例：长视频 BV1S7411S7Rg（10h）；基准 BV1GJ411x7h7（213s）；多P BV1tPFQzrEUG（每P 2–3min，用户指定；另登记 BV15s411T7pq 100P 备查）

## 1. attempt-1（旧构建）：abort 语义正确，prewarm 缺陷暴露

- 21:18:58 UIA 触发热重启（t=243.2 播放中）。状态行：`prewarm navigate ...&t=243`；prewarm renderer 创建。
- +20s prewarm 页 readyState=0/currentTime=0（**Visibility.Hidden → HwndHost 不创建 → CoreWebView2 不初始化**）。
- 30s 超时 abort：prewarm 销毁、旧页零中断续播（t 243→281 连续）、旧 renderer 保留。**失败回退语义验证通过**。
- 修复（f59967d）：prewarm 改 Visible + Margin=-20000 离屏 + UpdateLayout 先于控制器创建；RestartHistory（last 3）独立于 10s HUD。复审 code-level ADDRESSED，真机复验如下。

## 2. attempt-2（新构建）：三案例全 PASS

| 用例 | 触发 | 完成 | 编排总时长 | 路径 | 进度误差 | rate/volume |
|---|---|---|---|---|---|---|
| 长视频 10h | 21:42:27 | 21:42:29 | 2.0s | ?t= 生效 | 1630.3 vs 1630.0 = 0.3s | ok |
| 基准 213s | 21:43:34 | 21:43:38 | 3.9s | ?t= 生效 | 6.3 vs 6.0 = 0.3s | ok |
| 多P P1=138s | 21:44:34 | 21:44:41 | 7.2s | ?t= 生效 | 9.8 vs 9.0 = 0.8s | ok |

- RestartHistory 原文（长视频）：`[21:42:29] 热重启完成（?t= 生效，2.0s）：readyState=4, currentTime=1630.3, target=1630.0, buffered=1640.0; rate/volume restore -> "ok"`
- **?t= 结论：生效**（三案例均 UrlTimestamp 路径，脚本 seek 回退未触发；M0 未知数解决，M2 计划可直接用 ?t=）。
- 进程生命周期（长视频案例）：旧主 renderer 26036 销毁 ✓；12276 为**同站共享 iframe renderer**（新旧页共用，正确保留，非泄漏）；新主 renderer 5696 接管 ✓。
- 中断测量：swap 为同步切换"已在播放"的预热实例（hide-old 与 move-prewarm 间无 await），感知中断≈0；编排总时长 2.0/3.9/7.2s（含预热加载）记录在案。A2 的 ≤2s 中断以 swap 同步性+进度误差 ≤0.8s 佐证；帧级中断测量留 M1 Task 14（高速摄像/帧时间戳法）。
- 设置保持：清晰度/弹幕等经同源 localStorage 跨重启持久；键名实测 **bpx_player_profile**（主 profile）+ bilibili_player_smart_abr_switch_history_v0_1 / b_miniplayer / bilibili_player_dash_fawkes_config / bilibili_player_kv_config / bilibili_player_codec_prefer_reset / bilibili_player_gpu_renderer / bilibili_player_smart_abr_user_preference_v0_1。
- 倍速/音量：restore 脚本返回 ok（测试态 rate=1/vol=1/muted=true 保持）。

## 3. 未测/已知边界（诚实清单）

- 全屏态恢复：测试均窗口态，未测（原型捕获 fullscreen 字段；A2 全屏验收留 M1 Task 11/14）。
- 暂停态不捕获（PlayerState 无 paused 字段，brief 如此）：暂停中重启会落在播放态；M2/Task 11 再议。
- prewarm 窗口期新旧页同播（音频重叠风险）与 prewarm Focusable/焦点迁移：复审 Minor，携带至 Task 11 生产版处理。
- 预热超时/风控页回退：attempt-1 实证 abort 保旧+销毁 prewarm ✓。

## 4. 结论

M0-3 **PASS**（?t= 生效、三案例进度 ±0.8s、设置持久、失败回退正确、旧进程销毁）。