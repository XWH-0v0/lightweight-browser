# M0 验证门报告（go/no-go）

- 日期：2026-12-11（实测 20:29–21:56，Asia/Shanghai；连播段至 22:15 追加）
- 结论：**GO —— 四项全过，进入 M1**。无 fail 项；附实测修订与 M1/M2 携带注记。

## 逐项结论

| 门项 | 结论 | 关键数字/证据 | 报告 |
|---|---|---|---|
| 1a 宿主/登录/播放 | PASS | 首页✓ 扫码大会员✓ 重启后 SESSDATA 持久✓ 基准完整播完+10h 连续 26.75min✓ 单环境进程组✓ 有声用户确认✓ | m0-1a-host.md |
| 1b 进程记账 | PASS | GetProcessExtendedInfosAsync(SDK 1.0.4370.26)+PrivateUsage P/Invoke；HUD 与系统计数器同口径；renderer 平台 ~375MB；browser 共享进程 +2.4MB/min 增长注记；iframe 进程 6→8 累积实证 | m0-process-accounting.md |
| 3 热重启原型 | PASS | 三案例 ?t= 生效（2.0/3.9/7.2s 编排，进度误差 0.3/0.3/0.8s）；rate/volume restore ok；旧主 renderer 销毁、共享 iframe 正确保留；abort 保旧+销毁 prewarm 实证；设置键 bpx_player_profile | m0-hot-restart.md |
| 2+4 转交/代理 | PASS | qn112 大会员流 AVC/HEVC/AV1；deadline≈119min；cookie 最小集 {SESSDATA, buvid3}；缺 UA=403；d3d11va 硬解+物理 RTX 4070（非 MuMu）；直连/跟随代理双过→默认直连；32/8 缓存平台 377MB≤400 | m0-native-handoff.md |

## 供 M2 计划引用的实测结论

1. **cookie 最小集**：{SESSDATA, buvid3}（2 项实测播放成功；5 项亦过；清洗丢弃 bmg_af_sc 等逗号/JSON 值）。
2. **代理默认值**：直连（双路径均过；代理开启时页面走节点需跟随开关避免出口不一致）。
3. **?t= 结论**：生效（三案例 UrlTimestamp 路径；seek 回退保留为降级）。
4. **playinfo 契约**：data.dash.video[]/audio[] 含 codecid 7/12/13、qn 112…；backupUrl[] signed 备用镜像；dolby 对象/flac 字段存在；deadline−now≈119min。
5. **心跳参数**：M0 未观察页面心跳流量（属 M2 计划前置观察项，携带）。
6. **mpv 工程修订**：默认缓存 32MiB/8MiB（96/32≈460MB、48/16≈405MB 超标的实测）；必须 CA bundle（--tls-ca-file 或 schannel），TLS 验证不关；mpv≥0.42 支持 `\,` 转义（设计书已修订）；mpv.com 无控制台时 spawn mpv.exe 子进程（记账/采样注意）。

## 环境与安全注记

- **R10**：工作区进程沙箱使工作区内启动的 exe 降权（Untrusted IL）→ WebView2 必崩；真机运行一律 D:\deepseek_use\test\（用户指定）。开发/构建仍在工作区。
- 调试端口 9222 仅测试构建经环境变量启用；不进入发布默认。
- 法律画像保持：只复用页面已取到的 signed URL 与用户会话；未自签 WBI、未独立调 playurl。

## M1 携带注记（预算校准/设计补充）

- 连播（BV1tPFQzrEUG 自动换集）纯 Web 模式**无界**：P3 期间树 1.1→3.1GB 峰值（重叠+堆累积），换集后回落 ~1.4GB；锯齿峰值远超 1.5GB 树预算 → M1 watchdog/热重启为治病核心，软 800MiB/斜率 150MiB/10min 默认值将在 Task 14 以此曲线复校。
- 共享 browser/GPU 进程增长不在 per-tab 聚合内 → 树级压力信号与共享进程斜率纳入治理视野（不改已批准阈值）。
- prewarm 音频重叠/Focusable/焦点迁移、暂停态捕获、全屏恢复验收 → Task 11/14 携带。

## 连播终段（22:15 追加）

30min 连播（BV1tPFQzrEUG，21:45:17–22:15:22）完成：P1→P16 自动换集 15 次、零崩溃、进程数恒 8；树 private 峰值 **3173MB**（p3 重叠期）、终值 1754.7MB、P 内 GC 锯齿 1712–2174MB。**纯 Web 连播无界确认**（超 1.5GB 树预算）——M1 治理必要性实证，不改变门结论（门项验证机制可行性，治理属 M1 交付）。详见 m0-process-accounting.md §2。

**最终结论：GO，进入 M1。**