# M0-2/4 原生转交与代理双路径验证报告

- 日期：2026-12-11（实测 21:05–21:30，Asia/Shanghai）
- 执行：控制器主导真机验证（CDP 9222 注入 Skiff WebView2 + WMI 启动 mpv），用户协助听感确认
- 环境：Windows 11 26200；WebView2 Runtime 158.0.4370.61；mpv v0.42.0-269-gafd386480（shinchiro release 20261210，FFmpeg N-129782-ga08586ab6）
- 测试视频：BV1GJ411x7h7（基准，213s）；流取 qn=112（1080P 高码率，大会员）

## 1. mpv 来源与完整性

- 主包：https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-x86_64-20261210-git-afd386480c.7z
  sha256 `f91b579ecbbf620c7dcd4de100e5a79589fb5ea224e9d2e95c78c792d5eea63a`（实测一致）
- dev 包：mpv-dev-x86_64-20261210-git-afd386480c.7z
  sha256 `9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5`（实测一致）
- libmpv-2.dll 可得（tmp/mpv/dev/libmpv-2.dll，123,267,584 字节）。**GPL 构建**（shinchiro 该发布无 LGPL 变体）；个人自用无分发义务，可接受；M2 若改独立进程/分发需重议许可。
- 运行副本：D:\deepseek_use\test\mpv\（R10：工作区进程沙箱限制，真机运行一律出工作区）。

## 2. playinfo 契约（CDP 提取，页面已合法取到的流）

- `window.__playinfo__` 存在，code=0；`data.dash.video[]` 含 qn 112/80/64/32/16 × codecid 7(AVC)/12(HEVC)/13(AV1)；`audio[]` 30280/30232/30216；dolby 对象存在（type 0, audio null）、flac null。
- qn112 AVC：avc1.640032，bw≈5.25Mbps；HEVC：hev1.1.6.L150.90，bw≈1.34Mbps；AV1：av01.0.08M.08…，bw≈1.07Mbps。
- **URL 时效实测**：`deadline=1797001298`，提取时 `now=1796994157` → 差 7141s ≈ **119min**，证实 ~120min 过期（设计 §3 约束成立）。
- 签名参数：e/upsig/uparams/oi(IPv6 出口)/mid/trid/deadline/platform/pc；备份镜像 signed URL 在 `backupUrl[]`（estgoss→mirroralib 等）。
- 完整 playinfo 留档：D:\deepseek_use\test\playinfo.json（91,742 字符）。

## 3. 头转交与 cookie 最小集

- UA（WebView2 实际）：`Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36 Edg/158.0.0.0`
- Referer 固定 `https://www.bilibili.com`。
- 全量 cookie 26 项（CDP Network.getCookies 含 HttpOnly SESSDATA）；清洗丢弃 **bmg_af_sc**（值含逗号/JSON 形态）。
- **最小必需集实测 = {SESSDATA, buvid3}**（2 项播放成功：206 + 硬解 + AV 同步 0.000 + 自然退出）。5 项集 {SESSDATA, buvid3, b_nut, DedeUserID, bili_jct} 亦验证通过。SESSDATA 单项未测（不再缩减，2 项为已验证最小集）。
- 缺 UA 时 CDN 返回 **403**（系统 curl 默认 UA 实测）——UA 为必需头，证实设计约束。
- **UA 逗号 round-trip 证据**：mpv 日志 `Command line options:` 行中 `--http-header-fields=` 单值内 UA 的 `(KHTML, like Gecko)` 完整保留（mpv-tight32.log / mpv-final.log），且播放成功。
- **转义事实修订**：mpv 0.42 的 `--http-header-fields` 支持 `\,` 转义（实现者 Lua option-parse 探针，task-4-report §3；另有上述日志 round-trip 佐证）。设计书 §5.2.2/§3 "逗号不可转义" 为过时陈述，已修订。cookie 清洗规则保留（防御纵深 + 必需集外cookie无用途）。
  可复现验证：`mpv.com --no-config --http-header-fields="X: a\,b,Y: c" --log-file=t.log --length=0 --no-video --no-audio`（任意本地文件）后 grep t.log `Setting option 'http-header-fields'` 应见 `X: a,b` 与 `Y: c` 两字段还原。

## 4. TLS 与 GPU

- **mpv libcurl 无默认 CA trust store**：首试直连 `SSL peer certificate ... not OK / TLS certificate verification failed`（系统 schannel curl 同 URL 验证通过 ssl_verify=0）。解法：`--tls-ca-file=D:\Git\mingw64\etc\ssl\certs\ca-bundle.crt`（Mozilla CA bundle）。**验证保持开启**；M2 须随包/配置提供 CA bundle（或改 schannel 后端），不得默认关验证。
- **物理 GPU 确认**：`Device Name: NVIDIA GeForce RTX 4070 Laptop GPU`，Device ID 10de:2820，D3D11 feature level 12_1 —— 未选 MuMu 虚拟适配器（设计 §10.11 验证项通过）。
- 硬解：`Using hardware decoding (d3d11va)`，1920x1080 d3d11[nv12]，fixed pool 30 hw surfaces。

## 5. 播放与"EOF 早退"澄清

- 成功播放证据（--length 限时自然退出）：`AV: 00:01:09 / 00:03:32 (33%) A-V: 0.000 Cache: 141s/90MB` → `Exiting... (End of file)`；音频 AO wasapi 44100Hz stereo（aac 外部轨）。
- 曾观察 lavf `EOF reached` 于 1.2–2.9s，疑 CDN 切流；**判别实测**：系统 curl 同 URL（带 UA/cookie/Referer）h2 与 http1.1 均 1.3s 下完整 46.5MB（code 206 size=全量）→ CDN 无切流；EOF 为**全速下完整个文件后的真 EOF**（文件小于缓存上限时秒级下完）。浏览器 MSE 分段 Range 与 mpv 整文件下载行为差异所致表象，非风控。
- 听感：用户于 Skiff 页内 unmute 瞬间确认有声（21:0x，"吓我一跳"），随后静音继续曲线测试；mpv 侧全程 --mute=yes（音频轨解码正常，AO 初始化成功）。

## 6. 代理双路径（M0-4）

- 直连（无代理环境变量）：206 + 硬解 + 同步 0.000 + 自然退出 ✓
- 跟随系统代理（HTTP_PROXY/HTTPS_PROXY=http://127.0.0.1:7897 注入子进程）：同上 ✓
- 页面取流出口：系统代理关闭期间 WebView2 直连（IPv6 浙江移动，与 playinfo oi 一致）；mpv 直连同出口。**默认直连成立**；"跟随系统代理"开关保留（代理开启时页面走节点、mpv 需跟随以避免出口不一致）。
- 注：验证期间用户代理曾故障关闭后恢复；两路径均在代理可用时实测。

## 7. 内存预算真机调优（设计 §10.7 授权）

PrivateUsage（wrapper+player 合计，wrapper≈1MB）采样：

| 缓存配置 | 平台期 | 结论 |
|---|---|---|
| 96MiB/32MiB（设计原默认） | ≈450–465MB | 超 400 目标 |
| 48MiB/16MiB | ≈397→405MB（前 2min back-buffer 填充后平） | 临界超 5MB |
| **32MiB/8MiB** | **374–378MB，60s 内无增长** | **达标，定为 M2 本机默认** |

- 有界性成立：平台期平坦（377.8/377.6/376.1/378.2 噪声级）；4h 斜率 <5MB/h 留待 M2 A1 长播验收。
- 缓存秒数代价：32/8 时 Cache≈52s/31MB（1080P 高码率），换流/seek 余量充足。
- 采样方法注：mpv.com 在无控制台时会 spawn mpv.exe 子进程；按命令行 --log-file 标签过滤 pid 求和，避免串扰。

## 8. 结论

M0-2（转交契约/cookie/硬解/有界内存）与 M0-4（代理双路径）**PASS**，附两项 M2 必带修订：
1. mpv 默认缓存改 32MiB/8MiB（本机实测）；
2. 必须提供 CA bundle（--tls-ca-file 或 schannel 后端），TLS 验证不得关闭。
另记录：转义能力修订（§3）、最小 cookie 集 {SESSDATA, buvid3}、deadline≈119min。