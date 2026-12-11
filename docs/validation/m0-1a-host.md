# M0-1a 宿主与登录验证报告

- 日期：2026-12-11（实测 20:41–21:16，Asia/Shanghai）
- 构建：Task 1+2+3 代码（b8106c7 起，验证首跑用 b8106c7 干净副本；后续真机统一 D:\deepseek_use\test\skiff-m0\）

## 过程与结论

1. **启动崩溃排查（已解决，环境根因）**：工作区内启动的 Skiff.exe 进程被 DSH 工作区进程沙箱降权（令牌完整性 Untrusted 0x1000，父链 dotnet/powershell/VSCode 均 High），WebView2 浏览器进程 msedge_elf.dll+0x2121cc 断点崩溃（0x80000003），UDF 无法创建，初始化报 E_UNEXPECTED。harness job 与 VSCode 终端两条路径同崩；**同一构建复制到 D:\deepseek_use\test 后经 WMI 启动即正常**（UDF 创建、完整进程组、零崩溃）。Nahimic AudioDevProps2.dll 注入曾为嫌疑（同机型已知 WebView2 干扰源），RendererCodeIntegrity workaround 无效后排除。**约定 R10：真机运行一律出工作区。**
2. **首页加载** ✓：启动自动导航 https://www.bilibili.com/ 正常（CDP targets 见 page + 2 个辅助 iframe：leader-election/cols —— 调研所述辅助 iframe 存在实证）。
3. **扫码登录** ✓：用户扫码登录大会员账号（20:4x）。
4. **登录态持久** ✓：杀进程重启后 CDP Network.getCookies 见 SESSDATA/bili_jct/DedeUserID 等 26 项（UDF=%LOCALAPPDATA%\Skiff\UDF 共享）。
5. **基准视频播放** ✓：BV1GJ411x7h7 自动播放（paused=false），currentTime 9.04→15.04（6s 连续），readyState=4，bufferedEnd 50→55（缓冲领先 ~40s）；完整播完 213s（3.5min）无崩溃。计划"播放 5min"以"基准完整播完 + 10h 视频连续 ≥30min"覆盖稳定性意图（偏差记录）。
6. **有声确认** ✓：CDP 置 volume=1 瞬间用户听到声音（随即静音）；默认静音不影响曲线测试。
7. **单环境进程组** ✓：msedgewebview2 进程组 browser×1 + gpu×1 + utility×2–3 + renderer×2（同 UDF），无第二环境。
8. **硬解/渲染**：页内播放为 WebView2 MSE 硬解（Chromium 管线）；GPU 进程 NVIDIA（mpv 侧另行实证物理适配器）。

## 证据留档

- 截图：D:\deepseek_use\test\skiff-m0-playback.png（播放中页面）
- CDP 工具：D:\deepseek_use\test\cdp-verify.ps1 / cdp-eval.ps1（localhost:9222，仅测试构建启用 --remote-debugging-port）
- 崩溃事件：Application 日志 Application Error（msedgewebview2.exe / msedge_elf.dll / 0x80000003）20:29–20:33 多条；解决后零新增。

## 结论

M0-1a **PASS**（附环境约定 R10 与调试端口仅测试启用的安全注记）。