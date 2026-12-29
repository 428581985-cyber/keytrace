# KeyTrace AGENTS.md

## 桌面端 UI 设计铁律

修改或新增 `src/KeyTrace/Ui/` 下任何界面代码前，必须先阅读并严格遵循 [`docs/ui-design-system.md`](docs/ui-design-system.md)：

1. **严禁容器套容器**：右侧画布之上最多只有一层表面，禁止卡片套卡片、卡片套带框图表/键盘底框。
2. **Windows 11 设置（Fluent 2）架构**：左侧 `212px` 导航栏（左缘 `3×16px` 强调色竖条 + `Segoe Fluent Icons`）+ 右侧 `#232323` 抬升圆角画布 + `24–26px` 大页标题 + 慷慨留白（`32–36px`）。
3. **单页单一职责**：通过左侧导航分页展示不同视图，禁止把多个重型图表塞进同一屏。
4. **字体与色彩克制**：统一无衬线字体体系与 Fluent 2 暗色中性灰令牌（`#1C1C1C` / `#232323` / `#2B2B2B`），不堆砌高饱和大按钮与多余说明文字。

## 常用构建与测试命令

```powershell
dotnet build KeyTrace.sln -c Release --nologo
dotnet run --project tests/KeyTrace.Tests -c Release
```
