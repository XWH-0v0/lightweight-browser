# M1 验收报告（A2/A3/A6/A7）

- 日期：2026-12-11 20:06 – 2026-12-12 01:2x（Asia/Shanghai）
- 构建链：feat/m0-m1 @ 9fdef6e（终审修复波后）；真机实例 D:\deepseek_use\test\skiff-m1{c,h,i}（R10）
- 方法：CDP 9222（仅测试构建经环境变量启用）+ UIA 物理坐标 + Win32 前台/SendKeys + trace（SKIFF_LIFECYCLE_TRACE）+ 外部进程计数器交叉核对
- 结论摘要：**A2 PASS（测量法注记）／A3 降级与豁免 PASS、树预算 FAIL（设计校准待用户决策）／A6 安装包+冷启动 PASS、空载 FAIL（设计校准待用户决策）／A7 浏览 PASS、邮箱登录收发待用户协助**

## A2 热重启（纯 Web 模式）

| 项 | 结果 | 证据 |
|---|---|---|
| ≥3 次编排重启 | PASS | 手动 3 次（2.8/11.7/8.8s 编排）+ watchdog 自动 soft-budget 2 次（6.9s、2.7s）+ 非视频 tab AbortedNoState 0.0s |
| 切换中断 ≤2s | PASS（测量法注记） | swap 为同步切换"已在播放"的预热实例（hide-old 与 adopt 间无 await）；编排总时长含预热加载；未做帧级中断测量（诚实注记） |
| 进度恢复 ±2s | PASS | Verify 门（5s 窗 ±2s）三次手动均通过无 rollback；M0 三案例落地误差 0.3/0.3/0.8s |
| 倍速/音量/全屏恢复 | 倍速1.5/音量0.4/静音态恢复 ✓；**全屏恢复=站点 web-fullscreen best-effort，真机未验（开放项 I3）** | RUN1-3 after 读数 rate/vol/muted 保持；fullscreen 见开放项 |
| 设置保持 | PASS | 清晰度/弹幕经同源 localStorage（bpx_player_profile）跨重启持久（M0 键名实测） |
| 失败回退 | PASS | M0 attempt-1 超时 abort 保旧+销毁 prewarm 真机实证；非视频 AbortedNoState 保旧；orchestrator 故障矩阵 17 Facts |
| 旧 renderer 销毁 | PASS | 每次 oldGone=True；共享 iframe renderer 正确保留 |
| 10min 防抖 | PASS | 00:24 三次手动后窗口内无自动重复；00:57→01:18 间隔符合 |
| CSV restart 行 | PASS（buffer+导出待用户一次点击） | 00:57 AbortedNoState 行入 DiagnosticsLog；导出 CSV 已验表头+Blocked 6 行；Restart 行随下次导出呈现（代码+Fact 已验） |

## A3 后台治理（20 标签、19 隐藏 30min、默认阈值）

| 项 | 结果 | 证据 |
|---|---|---|
| 15+ 隐藏全降级 | PASS | 30min trace 分布 **Frozen=16 / Active=4**（3 豁免+1 活跃）；23min 时 Low=16 |
| 豁免零误伤 | PASS | 豁免恰 3：audible=1（playerAudible=True）、form=1（可见搜索框有值）、pinned=1；R24 修复后假豁免 7→1 |
| 激活恢复 ≤3s | PASS | Frozen 激活→ready 0.3s；加速 Discard 后激活→complete 0.29s |
| 全树 ≤1.5GB | **FAIL** | 30min 树 2584.3MB（27 进程）。根因：默认 DiscardAfter=2h，30min 仅 Frozen（suspend 不释放 private bytes）→ 规格阈值与树预算内在不相容。**设计校准提案待用户决策**：① DiscardAfter 默认改 30min（释放内存，代价重载频率）或 ② 树预算修订为 ~3GB（20 标签 Frozen 基线）。预_fix 对照：form 误豁免时 2606.5MB |
| 发声/表单/固定零误伤 | PASS | 三豁免 tab 30min 全程 Active（trace） |

## A6 轻量

| 项 | 结果 | 证据 |
|---|---|---|
| 安装包 ≤100MB | PASS | publish 单文件 65,477,365 B = 62.44MB（压缩 bundle，无 Trimmed；SHA 见 task-13 报告） |
| 冷启动首帧 ≤3s | PASS | 冷 0.88s / 热 0.7s（WMI 启动→主窗口标题出现；首帧=窗口首帧代理，注记） |
| 空载 ≤150MB 量级 | **FAIL** | 1 空白标签树 521.3MB（7 进程：WPF 壳+WebView2 browser/gpu/utility/renderer 基线）。**设计校准提案待用户决策**：空载预算修订为 ~600MB（WebView2 基线现实），或接受现状并修订规格 §6 |

## A7 日常浏览

| 站点 | 结果 |
|---|---|
| bing.com | PASS complete「搜索 - Microsoft 必应」 |
| baidu.com | PASS complete「百度一下，你就知道」 |
| news.sina.com.cn | PASS interactive（标题正常渲染） |
| github.com | PASS loading→标题呈现（直连慢，网络波动注记） |
| developer.mozilla.org | PASS interactive「MDN Web Docs」 |
| B 站登录态持久 | PASS 跨多次重启 SESSDATA 保持 |
| 163/QQ 邮箱登录收发 | **待用户协助**（凭据不在代理侧；开放项） |

## 拦截器（Task 12 Step 4 真机）

- iframe/子资源广告拦截：PASS — stackoverflow 加载期 Blocked 6 行（googletagmanager/doubleclick×2/33across/criteo/adsrvr），CSV 留档 D:\deepseek_use\test\m1-export.csv
- B 站不受影响：PASS — 播放/弹幕容器全程正常（allowlist 结构优先）
- 开关 live：代码+设置 reload 验证；真机 off-drill 未单独跑（开放项，低风险）
- 主文档导航到 blocklisted 域：doubleclick.net 导航→chrome-error（403 空体表现，与 R22 Document 覆盖一致）

## 终审携带补测项状态

| 项 | 状态 |
|---|---|
| form 豁免可靠页复测 | PASS（R24 后 A3b） |
| Low/Frozen 中间态 | PASS（trace 分布） |
| minimize IsVisible（R19） | 未测（开放项） |
| prewarm 豁免 trace | PASS（round-3 playerAudible + 无降级） |
| closing-mid-prewarm 孤儿 | 代码路径验证（终审确认无孤儿路径）；真机未 drills |
| audio-only 豁免（I2） | 代码+Tests；真机未测（开放项） |
| 全屏恢复（I3） | 站点 web-fullscreen best-effort 实现；真机未验（开放项） |
| per-tab 归属（C1） | PASS 真机：HUD 活跃标签自身 434.2MB（非全聚合）；soft-budget 按自身字节触发 |
| DeferLowMemory warrant-first（I1） | 代码+Fact；真机低压场景未 drills（32GB 机难复现） |

## 开放项汇总（不得静默放行）

1. **设计校准（用户决策）**：A3 树预算 vs DiscardAfter；A6 空载预算 vs WebView2 基线。
2. 邮箱登录收发（用户协助）。
3. 全屏恢复真机验证（I3）；audio-only 真机（I2）；minimize IsVisible（R19）；拦截 off-drill。
4. 帧级中断测量法（A2 注记）。
5. 终审 Minor 携带清单见 ledger（post-merge 可接受项已分诊）。