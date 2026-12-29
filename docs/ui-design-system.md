# KeyTrace 桌面端 UI 设计准则（Windows 11 Settings / Fluent 2）

> 本准则固化为 KeyTrace 桌面端所有窗口与页面的强制视觉与交互规范，参考 Windows 11 原生「设置」及 WinUI 3 应用（如 DeskBox）的设计语言。

---

## 铁律（红线，违反即返工）

1. **严禁容器套容器（Max Surface Nesting = 1）**
   - 右侧内容画布之上，**最多只允许一层**带背景/描边的卡片或扁平表面。
   - **禁止**：卡片里再套边框卡片、大卡片里套 3 个子卡片、卡片里套带边框的键盘底盘、直方图卡片里套 3 个带边框的小盒子。
   - 视觉层次必须优先通过 **留白间距、字号字重、1px 极细分割线** 建立，而不是不断加方框。

2. **单页面单一职责（左侧导航分页，禁止把所有图表硬塞一屏）**
   - 采用 Windows 11 设置经典双栏架构：**左侧固定轻量导航栏（`212px`）+ 右侧抬升圆角内容画布**。
   - 每个导航页只承载一个核心任务（例如 `键位热力图`、`按键榜单`、`频率直方图`），保证充裕留白与呼吸感。

3. **字体与图标绝对统一**
   - 正文与控件统一使用 **`Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI`**；仅纯数字对齐指标使用等宽字体 `Cascadia Mono, Consolas`。
   - 严禁在同一组件（如键盘键帽）内混用代码等宽体与中文 UI 字体。
   - 图标优先使用 Windows 11 原生 **`Segoe Fluent Icons` / `Segoe MDL2 Assets`** 细线矢量字形，风格与系统原生完全一致。

4. **克制色阶，拒绝喧宾夺主的高饱和大色块**
   - 界面大面积保持中性深炭灰，强调色（Emerald `#4ADE80`）只用于：**当前导航左缘竖条指示器、录制状态圆点、核心数据高亮与开关激活态**。
   - 禁止在页头堆砌多个高饱和彩色实心按钮。

5. **极简无废话（零多余注释）**
   - 不写装饰性副标题、图例长句或自嗨型解释文案；数据明细按需通过**悬停 Tooltip** 浮现。

---

## 色彩令牌（Win11 Fluent 2 Dark）

| 角色 | 色值 | 用途 |
| :--- | :--- | :--- |
| `ShellBg` | `#1C1C1C` | 窗口底层、左侧导航栏底色（无生硬垂直分割线） |
| `CanvasBg` | `#232323` | 右侧主内容画布（左上圆角 `8px`，顶/左 `1px` `#2E2E2E` 极细线） |
| `CardBg` | `#2B2B2B` | 单层 SettingsCard / 列表行表面（圆角 `6px`，`1px` `#353535` 极细边框） |
| `CardHover` | `#323232` | 列表行 / 导航项悬停态 |
| `ControlBg` | `#323232` | 下拉框、轻量按钮、分段控件底色（`1px` `#404040` 边框，圆角 `5px`） |
| `NavSelected` | `#2C2C2C` | 左侧导航当前选中项背景 + 左侧 `3×16px` 圆角强调色竖条 |
| `TextPrimary` | `#F3F3F3` | 页面标题、行主标题、核心数字 |
| `TextSecondary` | `#A0A0A0` | 辅助标签、次要数值 |
| `TextTertiary` | `#737373` | 弱化占位、排名序号 |
| `Accent` | `#4ADE80` | 品牌翠绿强调色（录制状态、选中竖条、频次主色） |
| `Danger` | `#E05A47` | 错误率 / 错键指示色 |
| `Warning` | `#D99B38` | 延迟 / 迟疑指示色 |

---

## 布局与留白规范

- **左侧导航栏**：宽 `212px`，项高 `36px`，左右内边距 `10px`，项间距 `3px`，圆角 `5px`。底部固定轻量操作区（状态 + 录制计数 / 开始练习 / 设置 / 暂停）。
- **右侧内容画布**：内边距 **`32px 36px 28px 36px`**，最大内容宽自然铺开，纵向支持轻量滚动（内容超出时平滑滚动，不挤压裁切）。
- **页面大标题（Page Title）**：`24px–26px SemiBold`，位于画布左上角；页面级筛选控件（时间范围、视图模式、导出按钮）水平右对齐置于标题行或紧邻的轻量单行工具区，**高度统一 `30px`**。
- **单层卡片列表（SettingsCard Pattern）**：相邻行垂直间距 **`4px`**，行高 `48px–58px`，内部左右留白 `16px`，绝不在行内部再嵌套边框盒子。

---

## 组件自检清单（提交 UI 改动前必查）

- [ ] 是否存在任何“带边框卡片套带边框卡片”？如有，立即剥离外框或内框。
- [ ] 右侧画布四周是否有充足留白（≥ 28px）？
- [ ] 当前页面是否只聚焦一件事，没有硬塞过多模块导致高度拥挤或文字裁切？
- [ ] 是否遵循 Win11 Fluent 2 暗色中性色阶，没有突兀的亮色大按钮？
- [ ] 所有图标、字体、圆角（`5px` 控件 / `6px` 卡片 / `8px` 画布）是否一致？

---

## 权威开源参考仓库

- [`microsoft/WinUI-Gallery`](https://github.com/microsoft/WinUI-Gallery)（`WinUIGallery/Pages/SettingsPage.xaml`）：微软官方 Windows 11 设置页与 Fluent 2 布局/字号标准参考。
- [`CommunityToolkit/Windows`](https://github.com/CommunityToolkit/Windows)（`SettingsCard` / `SettingsExpander`）：官方单层卡片规范（`SettingsCardSpacing = 4px`、分节标题 `Margin = 1,30,0,6`、页面边距 `36px`、`MaxWidth = 1000px`）。
- [`lepoco/wpfui`](https://github.com/lepoco/wpfui)（WPF-UI）：WPF 生态最具代表性的 Windows 11 Fluent 2 控件与 Mica 导航参考实现。
- [`iNKORE-NET/UI.WPF.Modern`](https://github.com/iNKORE-NET/UI.WPF.Modern)：纯 WPF 实现的现代 WinUI / Fluent 风格组件库。
- [`Tianyu199509/DeskBox`](https://github.com/Tianyu199509/DeskBox)：实际桌面产品中的 WinUI 3 设置页克制配色与留白参考。
