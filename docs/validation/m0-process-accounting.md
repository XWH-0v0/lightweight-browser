# M0-1b 进程内存记账原型验证报告

- 日期：2026-12-11（曲线 21:14:54–21:41:39 单视频 + 21:45 起连播补充，Asia/Shanghai）
- 实现：Task 2（3b58dc5 + 回退修复 a991b44）。主路径 `CoreWebView2Environment.GetProcessExtendedInfosAsync()`（SDK 1.0.4370.26 实测存在，含 AssociatedFrameInfos）+ `GetProcessMemoryInfo`(PROCESS_MEMORY_COUNTERS_EX.PrivateUsage) P/Invoke；WMI 子进程枚举回退已实现（旧 runtime  contingency）。10s DispatcherTimer 驱动，状态栏 HUD + Debug 输出。
- 交叉核对：外部 Win32_Process + Get-Process PrivateMemorySize64 求和（与任务管理器同源计数器），与 HUD 口径一致（HUD main=映射到标签的 renderer 合计；树=壳+全部 WebView2 进程）。

## 1. 单视频连续曲线（BV1S7411S7Rg 10h 正计时，静音播放）

| 时刻 | 播放时长 | HUD main（renderer） | GPU | utility | browser | 树 private | WebView2 进程数 |
|---|---|---|---|---|---|---|---|
| 21:19 | ~4min | 378.0 MB（2 renderer） | 303.7 | 33.7 | 100.0 | ~816 | 6 |
| 21:27:46 | ~12.9min | 371.5 MB | 251.3 | 33.3 | 119.8 | 864.8 | 8 |
| 21:38:19 | ~23.4min | 375.4 MB | 237.9 | 33.1 | 158.6 | 909.6 | 8 |
| 21:41:39 | ~26.75min | 374.3 MB | 260.6 | 33.0 | 164.9 | 917.9 | 8 |

- **renderer 平台 ~371–378MB 无单调增长**（计时器视频内容负载低）；GPU 237–304MB 波动（解码表面/合成缓存）；utility 稳定 ~33MB。
- **browser 进程 100→165MB 持续增长**（+65MB/27min ≈ 2.4MB/min）——共享进程增长不在 per-tab 聚合内，watchdog 斜率若只看 tab 聚合会漏掉共享增长；M1 设计注记：树级/系统压力信号（GlobalMemoryStatusEx）与共享进程记账需纳入治理视野（设计 §5.1.3 进程记账含 browser/GPU，但 per-tab 归属只算 renderer+辅助 iframe）。
- **辅助 iframe 进程累积实证**：进程数 6→8（leader-election/cols 等 iframe，调研"只增不减"画像在本机复现）；26.75min 内 +2 进程后稳定。
- 偏差记录：计划 30–60min，单视频段实为 26.75min（控制器计时误差）；不足部分由连播曲线（§2）补足，合计连续观察 >55min。
- 与 Edge 对照：未开 Edge Shift+Esc 同视频对照（避免双浏览器互扰）；以任务管理器同源计数器交叉核对代替，数量级 sanity：单 B 站标签 renderer ~375MB（26min）vs 调研 Edge 数小时 2GB——泄漏累积主要在更长时段与换集场景，见 §2。

## 2. 连播曲线（BV1tPFQzrEUG，每P 2–3min，自动换集，30min）

监控 21:45:17–22:15:22（每分钟采样，renbo-curve.txt 留档 D:\deepseek_use\test\）：

- **自动换集正常**：P1→P16（15 次自动切换），每P 129–138s；全程 paused=false，零崩溃。
- **进程数恒 8**：换集为 SPA 式同 renderer 集内切换（与单视频模式 iframe 进程累积画像不同）；泄漏表现为堆/缓存累积而非进程增殖。
- 树 private 轨迹：p1 1163MB → p3 期间 **峰值 3173MB**（21:51，新旧页重叠+堆累积）→ p4/p5 回落 1390–1404 → p6–p10 净累积 ~+90MB/P 至 1957 → p11–p16 锯齿振荡 1712–2174MB（P 内 GC 部分回收：2174→1884→1779；2075→1761）→ 终值 1754.7MB。
- **结论：纯 Web 连播 30min 内无界**（峰值 3.17GB、平台 1.7–2.1GB，均超 1.5GB 树预算）；锯齿来自换集重叠与 GC，非治理。M1 watchdog（软 800MiB/斜率 150MiB/10min）+ 保状态热重启为治病核心；本曲线为 Task 14 预算复校基准。
- 口径注：renbo 采样为树级（壳+全部 WebView2 进程）；per-tab HUD 口径见 §1。共享 browser/GPU 增长不在 per-tab 聚合内（§1 注记）。

## 3. 预算校准输入（M1 默认值依据）

- 单标签 renderer 平台 ~375MB（低负载内容）；软预算 800MiB 余量充足；高负载/弹幕密集内容待 M1 Task 14 复测。
- 共享 browser 增长 ~2.4MB/min 需树级 watchdog 或共享进程斜率补充（M1 设计注记，不改已批准阈值）。
- 记账原型结论：每标签数值与系统计数器同口径同数量级 ✓，曲线落盘 ✓。

## 4. 结论

M0-1b **PASS**（记账跑通、口径交叉核对一致、曲线与构成观察落盘；附共享进程增长设计注记）。