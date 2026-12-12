# Skiff UI 主题化设计（Chrome 风格 + 明暗主题）

日期：2026-12-12 · 状态：待批准
上游：用户请求"优化 UI，和 Chrome 浏览器风格类似就行，支持明、暗主题"；信息密度裁定 **B（纯 Chrome 极简壳，治理信息全进诊断/菜单）**；技术路线 **1（手写主题字典 + 控件模板，零新依赖）**。

## 1. 意图与 Why

Skiff 现有壳是功能优先的 WPF 默认样式：硬编码浅色、emoji 按钮、文字按钮工具栏、4 行开发者状态条。用户要 Chrome 式观感（圆角标签、胶囊地址栏、图标按钮、柔和灰阶）+ 明/暗/跟随系统主题。Skiff 的内存治理特色**不丢**：从壳上移除的信息必须全部在诊断窗口/任务管理器可达（B 裁定的边界）。

## 2. Goals / Non-goals / Anti-goals

**Goals**
- Chrome 式壳：圆角标签条（＋号在标签条尾）、图标工具栏（← → ⟳ + 胶囊 omnibox + ☆ + ⋮）、扁平书签栏。
- 明/暗/跟随系统三态主题，持久化（settings.json additive），运行时即时切换，覆盖主窗口 + 设置/诊断/任务管理器三子窗口。
- ⋮ 菜单收纳 Skiff 功能：新建标签、热重启、任务管理器、诊断、设置、主题子菜单、退出。
- 治理信息的 Chrome 式表达：休眠标签（Low/Frozen/Discarded）标题淡化；发声标签喇叭图标；固定/裁剪小图标；状态 tooltip 保留。
- 壳消息（书签/重启进度/错误）用**自动隐藏底部细条**（气泡替代，见 §5  airspace 约束）。
- 后退/前进/刷新按钮接线现有 CoreWebView2 能力；星标显示当前页已收藏态。
- 全部现有快捷键/行为不变（Ctrl+T/W/L/D、F5、F11、Alt+←/→、Shift+Esc）。

**Non-goals**
- 标签入标题栏（保持 Windows 原生标题栏；WindowChrome 自绘caption 是另一工程）。
- favicon 获取与显示（标签只有标题+图标装饰）。
- 网页内容强制反色（站点自己的颜色不动）。
- 书签管理 UI（增/改沿旧；删除仍无 UI）。
- 第三方主题库、HTML 壳重写。

**Anti-goals**
- 治理信息彻底消失（诊断窗口必须承接：内存 HUD 摘要、重启历史、事件日志照旧）。
- 再引入硬编码颜色（一切颜色走主题资源键）。
- 破坏现有 drill 接缝：关键控件保留 x:Name（HotRestartButton/SettingsButton/DiagnosticsButton/BookmarkButton/NewTabButton/AddressBar/TabStrip/BookmarkBar）；元素类型变化允许（Button→MenuItem），code-behind 仅用 .IsEnabled/.Click 的保持兼容。
- 单文件发布引入新 NuGet 依赖。

## 3. 约束

- WPF **airspace**：BrowserSurface 是 HwndHost，WPF 元素不能叠在网页上 → "气泡"只能是内容区外的自动隐藏细条（出现时内容轻微让位，可接受）。
- net10.0-windows WPF + net10.0 Core；Core 不沾 WPF；UI 线程仿射。
- settings.json additive（R23 风格）：旧文件无 theme 字段 → "system"。
- 主题跟随系统：读 HKCU `...\Themes\Personalize\AppsUseLightTheme`（1=明/0=暗），`SystemEvents.UserPreferenceChanged` 监听变更；读失败 → 明（fail-safe 默认）。
- Win32 MessageBox（确认框/错误框）跟随 Windows 系统主题而非应用主题——接受，不自绘对话框。
- 发布仍单文件压缩 bundle；图标用 Path 几何手绘，无图片资源新增。

## 4. Approaches（已裁定）

1. **手写主题 ResourceDictionary + 控件模板**（✅ 用户选定）：Light/Dark 两套画笔字典 + 隐式样式/模板，DynamicResource 全域，运行时换字典。零依赖、观感可控、与现有自绘风格一致；代价是 XAML 工作量。
2. 第三方 WPF 主题库（ModernWpf/WPFUI）：Fluent 而非 Chrome，样式主权在库，与 HWND 宿主/自绘控件潜在冲突，引入依赖。排除。
3. WebView2 HTML/CSS 壳重写：推翻现有架构，数倍工作量。排除。

## 5. 设计

### 5.1 主题基础设施
- `src/Skiff/Themes/Light.xaml`、`Dark.xaml`：ResourceDictionary，画笔键（SolidColorBrush，键名两字典一致）：
  `WindowBg, TabStripBg, TabActiveBg, TabInactiveBg, TabHoverBg, ToolbarBg, OmniboxBg, OmniboxBorder, TextPrimary, TextSecondary, TextDisabled, BorderSubtle, Accent, AccentText, HoverOverlay, PressedOverlay, BubbleBg, Danger, IconFill, Separator`。
  - Light（Chrome 参考值）：TabStripBg #DEE1E6，TabActive/Toolbar #FFFFFF，OmniboxBg #F1F3F4，TextPrimary #202124，TextSecondary #5F6368，BorderSubtle #DADCE0，Accent #1A73E8，Danger #D93025。
  - Dark：TabStripBg/WindowBg #202124，TabActive/Toolbar #35363A，OmniboxBg #202124，TextPrimary #E8EAED，TextSecondary #9AA0A6，BorderSubtle #5F6368，Accent #8AB4F8，Danger #F28B82。
- `src/Skiff/Themes/Controls.xaml`：隐式样式 + 模板（Button 扁平圆角 hover/pressed、TextBox、CheckBox、ComboBox、ListView/GridView、DataGrid、ScrollBar 最小模板、ContextMenu/MenuItem、ToolTip），全部 DynamicResource 引用画笔键。App.xaml 合并 Controls + 当前主题字典。
- `src/Skiff/Themes/Icons.xaml`：Geometry 资源（Back/Forward/Reload/Star/StarFilled/Menu/Pin/Close/Speaker/Crop/Plus/Exit），Path 数据手绘，按钮模板用 Path+IconFill。
- `src/Skiff/Services/ThemeManager.cs`（静态）：`Apply(string mode)`（system→解析注册表）、`Current`（生效的 light/dark）、`Mode`（配置值）；换 App.Resources.MergedDictionaries 中的主题字典（Controls 不动）；订阅 UserPreferenceChanged（仅 system 模式响应）；`SetAndPersist(mode)` 供菜单即时切换（读盘→改 Theme→原子写）；**`event Action? Changed`**（任何生效主题变更时触发，供设置窗口联动与 WebView2 背景广播）。
- Core：`SkiffSettings` additive 位置参数 `string Theme = "system"`（置于 DoNotDisturb 之后）；`SettingsForm` 归一化（非 system/light/dark → system）+ 校验往返；`SettingsDto` 同步。
- **主题写者裁定（builder check Q1，我的裁定）**：菜单与设置窗口都是写者，但**活体联动**——ThemeManager.Changed 触发时已打开的设置窗口同步其主题 ComboBox；设置保存时主题取 ComboBox 当前值（已被联动刷新，不会静默回滚菜单的选择）。菜单 SetAndPersist 是**仅主题字段的读改写**，不走 SettingsForm 全量校验（表单有非法值也不挡主题切换）；设置保存维持现有全或无校验。RestoreDefaults 把主题一并打回 system（"恢复默认"语义，文案注明）。

### 5.2 主窗口壳（MainWindow.xaml 重排）
```
[原生标题栏]
[TabStripBg 标签条：圆角标签(顶部圆角8) … ＋]
[ToolbarBg 工具栏：← → ⟳ | 胶囊Omnibox(圆角16,高32) | ☆ ⋮]
[书签栏：扁平文字按钮]
[网页内容 BrowserSurface]
[底部细条 BubbleBg：默认 Collapsed，消息时出现，4s 无新消息自动隐藏]
```
- 标签模板：标题（ellipsis，MaxWidth 180）+ 装饰图标（固定 Pin / 裁剪 Crop / 发声 Speaker，小尺寸 Path）+ 悬停/激活显示 Close；激活标签背景与工具栏连续（Chrome 视觉）；Low/Frozen/Discarded 标题 Opacity 0.55（休眠观感），tooltip 含状态标签+内存数字（信息按需）。**标签上不再显示内存数字与状态点**。
- TabItemViewModel 重塑：去 MemoryText/StateBrush，加 `IsAudible`、`LifecycleState`（供淡化触发器）、保留 StateLabel（tooltip）；内存数字进 tooltip（ResolveTabAttribution 仍计算，仅展示位置变）。
- 工具栏：Back/Forward 按 ActiveCore.CanGoBack/CanGoForward 启用（TabsChanged 时刷新）；Reload 按 core 存在启用；☆ 当前 URL 已收藏 → StarFilled（TabsChanged/收藏后刷新）；⋮ 打开 ContextMenu。
- ⋮ 菜单项（保留 x:Name 接缝）：新建标签 / **热重启 HotRestartButton**（MenuItem，IsEnabled 逻辑沿用）/ 任务管理器 / **诊断 DiagnosticsButton** / **设置 SettingsButton** / 主题子菜单（跟随系统/明亮/黑暗，当前项打勾，点击 SetAndPersist 即时生效）/ 退出。
- 移除：NavigateButton（Enter 导航保留）、底部 4 行状态条（ShellStatus/MemoryStatus/RestartStatus/RestartHistory TextBlock）。
- code-behind：ShowShellStatus/ShowRestartStatus → 底部细条；内存 HUD 摘要与重启历史改供诊断窗口（见 5.3）；RefreshTabBadges → 刷新装饰/淡化/tooltip；CreateStateBrush/StateBrushCache 删除（TabBadge.StateColor 保留供诊断/任务管理器）。
- **气泡语义裁定（builder check Q3，我的裁定）**：细条只承载**面向用户的摘要**（"已添加书签"、"热重启进行中…"、"热重启完成（13.9s）"、错误摘要）；技术行（prewarm navigate/wait ready 等）改走 Debug.WriteLine + 诊断窗口"重启进度"活体行（MainWindow 保留最新进度字符串，诊断窗口 2s 定时器拉取）。**粘滞规则**：重启进行中气泡保持显示（不自动隐藏）直到出结果；错误类停留 8s；普通消息 4s；周期性采样失败不进细条（只进诊断内存摘要行，避免每 10s 闪烁）。
- 发声判定：`Audibility.IsAudible(false, monitor.LatestState) || monitor.IsMediaAudible`（与 LifecycleEngine 同式），10s tick + TabsChanged 刷新（≤1 tick 滞后与现状一致）。

### 5.3 子窗口
- 三窗口 XAML 硬编码色 → DynamicResource；控件走 Controls.xaml 隐式样式。
- **诊断窗口承接治理信息**：顶部加"内存摘要"行（MainWindow 供 `Func<string>`，即原 MemoryStatus 文案）；重启历史区（构造已接收 restartHistory provider，现渲染于事件日志——保持）；事件日志/CSV 导出照旧。
- 设置窗口：顶部新增"外观"节——主题 ComboBox（跟随系统/明亮/黑暗）+ 说明；保存走现有 SettingsForm 流（主题随保存生效）；底部剧场裁剪说明文案更新（🎬 按钮已移入标签右键菜单）。
- 任务管理器：仅换肤，行为不变。

### 5.4 标签右键菜单（新）
标签 Border 加 ContextMenu：固定/取消固定、剧场裁剪开/关、关闭标签（复用现有 handler 逻辑，Tag 传 TabId）。原 🎬/📌 按钮移除（B 裁定）；pin/crop 状态以小图标显示在标签上。

### 5.5 WebView2 宿主背景与原生标题栏（builder check Q2/Q4，我的裁定）

- **宿主背景跟随主题**（Chrome 行为；不属于"网页强制反色"）：`CoreWebView2.DefaultBackgroundColor` 明=#FFFFFF / 暗=#202124。覆盖**全部控制器创建路径**：TabManager 初始/重建（configureCore 缝）+ HotRestartService 预热控制器（绕过该缝，需单独设置）；主题切换时广播到所有活控制器（TabManager 枚举 + 热重启服务预热实例接缝），杜绝"切暗色后热重启过的标签白底/白闪"。
- **原生标题栏跟随应用主题**：`DwmSetWindowAttribute(DWMWA_USE_IMMERSIVE_DARK_MODE=20)` best-effort 应用于主窗口与三子窗口（仍是原生标题栏，非自绘 caption）；旧系统/调用失败静默回退。明暗截图标题栏一致。

### 5.6 行为保持清单
会话/书签/生命周期/看门狗/热重启编排/拦截/快捷键/单实例/F11/最小化 IsVisible（R19）全部不动；drill 接缝 x:Name 保留；settings 旧文件兼容；theme 缺省 system。

## 6. 验证

- Core 单测：Theme 字段归一化/往返/旧 JSON 兼容（SettingsForm/SkiffSettings 既有测试模式扩展）。
- build 0 警告；全量测试绿（326 + 新增）。
- 真机 drill（R10 + seam 流程）：明/暗/跟随系统切换（含系统主题变更跟随）；四窗口全换肤 + 标题栏暗色对齐；← → ⟳ ☆ ⋮ 功能；菜单热重启/诊断/设置/任务管理器；气泡出现/自动隐藏/重启粘滞；休眠淡化与喇叭图标；标签右键 pin/crop；主题跨重启持久；**暗色下新标签/刷新/热重启无白闪**；设置窗口主题 ComboBox 与菜单活体联动；F11/快捷键回归；发布尺寸记录。
- 截图留档明暗两套（证据）。

## 7. 留给实现者的

- 画笔键具体色值可在 Chrome 参考值附近微调（对比度可读为准）；模板细节（圆角/间距/字号）按 Chrome 观感自定。
- ScrollBar/DataGrid 模板深度自定（最小可用即可，暗色下不刺眼）。
- 图标 Path 数据自绘（简单几何，可识别即可）。
- 气泡细条高度/动画自定（出现不突兀为准）。
- 任务顺序与测试粒度由计划定。