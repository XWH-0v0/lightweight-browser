# M1 Task 9 生命周期引擎真机验证（加速档 10s/20s/30s）

- 日期：2026-12-11 22:4x–23:1x（Asia/Shanghai）；构建 bbe9001（fix round 1 后）；D:\deepseek_use\test\skiff-m1c\
- 设置：%LOCALAPPDATA%\Skiff\settings.json lifecycle={lowAfter:10s, frozenAfter:20s, discardAfter:30s, audioProtection:60s}；**验证后已删除恢复默认**。
- 驱动方式：CDP 9222 导航/播放/滚动 + UIA 定位标签标题 BoundingRectangle 物理坐标点击激活（**注：pwsh 非 DPI-aware，GetWindowRect 虚拟坐标曾致点击落错——已改用 UIA 物理坐标**）。

## 结果

| 项 | 结果 | 证据 |
|---|---|---|
| 隐藏无声标签降级 | PASS | 多轮：隐藏 silent 标签 +22s 存活、+35/+37s 已 Discard（≈30s 配置）；Discard 保留标签条目 |
| 隐藏发声标签豁免 | PASS（2 标签场景）/ **多标签场景不一致，开放项** | 2 标签：hidden+36s 存活 paused=false/muted=false/vol=0.05；3 标签三轮：发声 tab 仍被 Discard（隐藏前已验证播放中）。round 2 已加 SKIFF_LIFECYCLE_TRACE 逐 tick 信号追因中 |
| 固定标签豁免 | PASS | session 手改 isPinned=true → 重启恢复 → 隐藏 +40s 存活 |
| 表单输入豁免 | 未测（开放项） | passport.bilibili.com/login 无 input（页面结构/网络波动）；待 Task 14 用可靠表单页复测 |
| Discard 后激活重建+滚动恢复 | PASS | home 滚动 800 → 隐藏降级 → 点击激活 → 重建 → scrollY=800、URL 正确 |
| Low/Frozen 中间态 | 部分 | 进程级证据仅到 Discard；TrySuspend/TargetLevel 中间态未单独观测（Task 14 补） |
| minimize IsVisible（R19） | 未测 | Task 14 补 |
| 预热豁免钩子（R6） | 接口在位 | Task 11 接线后验证 |

## 排查过程中排除的伪影（记录防再犯）

1. 控制器鼠标点击会 toggle 暂停自动播放中的视频 → 隐藏后无声 → 正确降级（非引擎缺陷）。改为仅 paused 时 play()。
2. pwsh 非 DPI-aware → GetWindowRect/SetCursorPos 坐标虚拟化 → 点击落地址栏/标题栏 → "激活失败"伪影。改 UIA BoundingRectangle。
3. session.json 恢复污染场景（旧标签重建）→ 场景运行前删除 session.json。
4. 网络波动（github 直连超时）致导航失败 chrome-error → 用例改 bilibili 域。

## 开放项（携带 Task 11/14）

- ~~多标签场景发声豁免不一致~~ **已解决（round 3，40973a5）**：根因=隐藏 controller 的 CoreWebView2.IsDocumentPlayingAudio 恒 false；修复=monitor player 信号（paused=false∧muted=false∧volume>0）OR core 信号（Core 纯 helper Audibility + 10 Facts）。复验（skiff-m1e，trace3）：3 标签场景 video hidden+40/50s 存活，playerAudible=True，无 Frozen/Discard ✓。
- 残留语义（Minor 携带）：发声信号到达前已降到的 Low 不被豁免回升（豁免=保持 current）；发声 tab 理想应回 Active。Task 11/14 议。
- 表单豁免、Low/Frozen 中间态、minimize IsVisible：Task 14 验收补测。
- round 3 实现者关注：video 元素移除未导航时 LatestState 可能 stale→过度豁免；隐藏页定时器节流延迟 paused=true 上报；audio-only 页面未覆盖。