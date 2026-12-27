# <img src="assets/keytrace.svg" alt="KeyTrace" width="32" height="32" align="absmiddle" /> KeyTrace

> **Windows 本地优先的全局击键采集与科学错键归因引擎**：用 Raw Input 采集全局击键，用 UI Automation 读上屏文字，从日常工作中找出训练器看不见的真短板。

**简体中文** · [English](README.en.md) · 🌐 **[官方网站 (keytrace.me)](https://keytrace.me)** · ⚡ **[在线直接练习 (app.keytrace.me)](https://app.keytrace.me)** · 💬 **[提交 Issue](https://github.com/428581985-cyber/keytrace/issues)**

[![Website](https://img.shields.io/badge/Website-keytrace.me-10b981.svg)](https://keytrace.me)
[![Online App](https://img.shields.io/badge/在线练习-app.keytrace.me-059669.svg)](https://app.keytrace.me)
[![CI](https://github.com/428581985-cyber/keytrace/actions/workflows/ci.yml/badge.svg)](https://github.com/428581985-cyber/keytrace/actions/workflows/ci.yml)
[![Release](https://github.com/428581985-cyber/keytrace/actions/workflows/release.yml/badge.svg)](https://github.com/428581985-cyber/keytrace/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6.svg)](#下载与打包)
[![Local-First](https://img.shields.io/badge/Privacy-100%25%20Local%20JSONL-teal.svg)](#隐私与安全声明)
[![Web Companion](https://img.shields.io/badge/Suite-KeyTrace%20Web%20(AGPL--3.0)-blue.svg)](https://github.com/428581985-cyber/keytrace-web)

<p align="center">
  <a href="https://www.bilibili.com/video/BV1vhS7zUECh/">
    <img src="assets/keytrace-video.webp" width="680" alt="让日常打字决定下一次练什么" />
  </a><br />
  <a href="https://www.bilibili.com/video/BV1vhS7zUECh/">▶ 在 B 站观看 KeyTrace 宣传片（1:28）</a> · <a href="https://keytrace.me/">在官网直接播放（keytrace.me）</a>
</p>

> [!TIP]
> **如果你希望一步安装「网页自适应训练器 + 桌面实时采集器」全套闭环体验：**
> 推荐直接从 **[KeyTrace Web](https://github.com/428581985-cyber/keytrace-web)** 一键安装整合包 **KeyTrace Suite**（无需分别下载配置两个仓库）：
> ```powershell
> irm https://raw.githubusercontent.com/428581985-cyber/keytrace-web/main/scripts/install-suite.ps1 | iex
> ```
> 若你只需要轻量独立的 Windows 采集器、离线 HTML 统计看板或 CLI 命令行工具，请继续阅读下文。

KeyTrace **100% 独立可用**：自带原生桌面实时窗口、系统托盘控制、零外链离线 HTML 统计看板与单文件双拼练习页，无需后端或联网。也可按需在 `config.json` 中设置 `webPracticeUrl` 接入独立的配套网页训练器 **[keytrace-web](https://github.com/428581985-cyber/keytrace-web)**（AGPL-3.0 许可）。

> **隐私与安全声明**
> 1. 本工具会记录你的击键，**全部数据只存在本地、不联网、不上传**。默认不自启，且内置密码管理器/银行客户端排除名单与 `--no-text` 纯键码模式。
> 2. 它的行为特征接近键盘记录器，杀软可能会误报拦截；源码完全公开，你可以自己编译与审计。

## 悬浮条实时归因演示

<p align="center">
  <img src="assets/demo-mini-hud.gif" alt="KeyTrace 悬浮条实时识别字词、错键归因与改措辞过滤演示" width="840" />
</p>

> 实机在记事本中的实时捕捉效果：精准抓出真手滑（`错词「keytrace」R→A`），自动过滤思考停顿（`停顿 · 改措辞`）与连续退格改词（`连删 9 次 · 改措辞`），上屏后回归 `✓ 流畅`。

| 网页端 · 中文小鹤双拼（声韵解耦 + 监控联动） | 网页端 · 英文盲打（屏蔽中文输入法干扰） |
| :---: | :---: |
| ![中文双拼自适应练习演示](assets/demo-zh-practice.webp) | ![英文盲打自适应练习演示](assets/demo-en-practice.webp) |

> 配套网页自适应训练器（`app.keytrace.me` / KeyTrace Suite）：声韵解耦双拼练习、英文免切换输入法盲打，与桌面日常监控自动闭环联动。

## 为什么做这个工具

keybr 这类传统训练器只在它自己的练习题里测你。真实工作中打什么、错在哪、哪些符号/双拼键其实按得吃力，它完全看不见，也不管中文双拼声韵冲突与编程符号。

我自己的真实案例：合成练习里练了 12 天，准确率看似 92%；但日常真实输入里退格率占到 9%，还有很多隔了近一秒才按出来的犹豫键。看不见这些真实短板，练习就会陷入平台期。

## 科学归因与工程特性

为避免「只要按了退格就误判成手滑」导致排名失真，KeyTrace 落地了多项基于打字归因研究的过滤机制（详见 [docs/stats-schema.md](docs/stats-schema.md)）：

- **Inputlog 个体化停顿门槛**：单键停顿阈值取 `min(该键 IKI 中位数 × 3, 全局 p50 × 2)`，防止 `Tab`/`Enter`/`;` 上的思考停顿伪装成打错或漏判。
- **确认纠错闸门**：严格区分「删掉后原位补打其它字符（`typos`，计入弱键）」与「删掉不补的结构修改（`typosUnreplaced`，如敲了 `{` 后改代码删掉，不污染排名）」及连带删字（`collateral`）。
- **中文拼音层 vs. 选字层分离**：结合 `comp` 组字中间态事件与 Windows 注册表双拼方案读取（内置及自定义槽位），把拼音层打错和选字框错字（上屏 3 秒内空缓冲区退格）分开计数。
- **批量上屏与合成事件过滤**：剔除 `keys == 0` 粘贴、`printable > keys` 的 IDE 自动补全、快捷键及 `sc == 0` 合成按键。
- **盲标校准工具（`keytrace label`）**：导出无机器判定的盲标表，用真金标核验归因精度，杜绝确认偏误。

## 下载与打包

### 从 GitHub Releases 下载独立版

前往本仓库 [Releases](https://github.com/428581985-cyber/keytrace/releases) 下载 `KeyTrace-<version>-win-x64.zip` 与 `SHA256SUMS.txt`（自包含单文件构建，已内置 .NET 8 运行时与字表/图标，无需预装 .NET SDK）：

```powershell
Get-FileHash .\KeyTrace-v0.1.0-win-x64.zip -Algorithm SHA256
```

解压后即可使用：
- 运行 `keytrace run` 启动常驻托盘录制（托盘左键打开实时统计窗口，右键一键打开离线统计看板），或双击 `keytrace.exe`。
- 如需开机以最高权限自启（捕获管理员窗口内的击键），可运行解压目录中的 `scripts\install-task.bat`。

### 本地构建与打包

环境要求：Windows + [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
dotnet build -c Release
dotnet run --project tests/KeyTrace.Tests -c Release
powershell -ExecutionPolicy Bypass -File scripts/package-release.ps1 -Version v0.1.0
```

## 常用命令

```bash
keytrace run                         # 常驻录制与托盘控制，Ctrl+Alt+P 暂停
keytrace ui                          # 打开或唤醒桌面实时窗口
keytrace pause | resume | stop

keytrace stats                       # 统计最近 7 天 -> ~/.keytrace/stats.json + typos.jsonl
keytrace stats --since all           # 全部历史
keytrace stats --acc-threshold 95    # 准确率低于阈值时打印护栏提醒

keytrace label                       # 导出盲标校准表
keytrace export --format csv         # 导出 CSV（还支持 keybr / json）

keytrace words                       # 生成弱键中文双拼练习串
keytrace words --lang sym            # 生成弱符号编程练习串

keytrace dashboard                   # 生成零外链单文件 HTML 统计看板
keytrace drill                       # 生成单文件双拼练习页（支持 --record 回流）
```

## 可选配置（`%USERPROFILE%\.keytrace\config.json`）

```json
{
  "showMiniHud": false,
  "captureText": true,
  "imeOverride": null,
  "extraExclusions": [],
  "webPracticeUrl": null
}
```

- `captureText`：是否采集 UIA 上屏文字；设为 `false` 即等同纯键码模式。
- `imeOverride`：手动指定方案（如 `"shuangpin/xiaohe"`、`"full-pinyin"`）；默认自动读取 Windows 注册表。
- `webPracticeUrl`：配套网页训练器地址（例如本地或自部署的 **[keytrace-web](https://github.com/428581985-cyber/keytrace-web)**，使用 KeyTrace Suite 会自动写入 `http://localhost:3000`）。

## 许可

[MIT](LICENSE)（第三方数据与思路署名见 [NOTICE](NOTICE)）。可选配套网页项目 [keytrace-web](https://github.com/428581985-cyber/keytrace-web) 为独立仓库，采用 AGPL-3.0 许可。
