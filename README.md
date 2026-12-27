# <img src="assets/keytrace.svg" alt="KeyTrace" width="32" height="32" align="absmiddle" /> KeyTrace

> **KeyTrace** 是一个免费、开源的在线打字练习项目（[app.keytrace.me](https://app.keytrace.me)），支持中文全拼、双拼（含小鹤/自然码/微软/搜狗/首道及自定义双拼）、英文盲打、代码符号与数字练习。  
> **本仓库为配套的可选 Windows 桌面端工具**：在本地采集日常输入中的错键与停顿统计（零明文隐私架构），自动反哺网页端，让你的日常打字决定下一次练什么。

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
> **零门槛快速上手：**
> - **直接练习（全平台浏览器）**：打开 **[app.keytrace.me](https://app.keytrace.me)** 即可免登录开始自适应打字练习，无需安装任何软件。
> - **联动日常错键统计（Windows 10/11）**：前往本仓库 [Releases](https://github.com/428581985-cyber/keytrace/releases/latest) 下载并安装最新的 `KeyTrace-Setup-*.exe` 安装包，启动后 `app.keytrace.me` 会自动通过本机 `127.0.0.1:18321–18325` 同步脱敏后的键位聚合统计。

本桌面端同样**可独立离线使用**：自带原生实时统计主窗口、任务栏/桌面悬浮条与系统托盘控制；并与开源网页训练器 **[keytrace-web](https://github.com/428581985-cyber/keytrace-web)**（AGPL-3.0 许可，线上入口 `app.keytrace.me`）无缝联动。

> **隐私与安全声明（零明文架构）**
> 1. **绝不记录明文、绝不上传数据**：所有击键与错键统计均在本机内存中归因、仅将脱敏后的键位聚合指标写入本地磁盘；网页端只通过本机只读桥接获取聚合统计，不接触任何打字原文，且内置密码框（UIA `IsPassword`）与敏感应用排除名单。
> 2. **杀软误报说明**：由于需要全局 Raw Input 监听击键，未签名版本可能触发部分杀软启发式误报；源码完全公开，支持自行审计与编译。

## 悬浮条实时归因演示

<p align="center">
  <img src="assets/demo-mini-hud.gif" alt="KeyTrace 悬浮条实时识别字词、错键归因与改措辞过滤演示" width="840" />
</p>

> 实机在记事本中的实时捕捉效果：精准抓出真手滑（`错词「keytrace」R→A`），自动过滤思考停顿（`停顿 · 改措辞`）与连续退格改词（`连删 9 次 · 改措辞`），上屏后回归 `✓ 流畅`。

| 网页端 · 中文小鹤双拼（声韵解耦 + 监控联动） | 网页端 · 英文盲打（屏蔽中文输入法干扰） |
| :---: | :---: |
| ![中文双拼自适应练习演示](assets/demo-zh-practice.webp) | ![英文盲打自适应练习演示](assets/demo-en-practice.webp) |

> 配套网页自适应训练器（`app.keytrace.me`）：声韵解耦双拼练习、英文免切换输入法盲打，与桌面日常监控自动闭环联动。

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

### 从 GitHub Releases 下载安装包（推荐）

前往本仓库 [Latest Release](https://github.com/428581985-cyber/keytrace/releases/latest) 下载 `KeyTrace-Setup-<version>-win-x64.exe` 中文安装向导或绿色版 `KeyTrace-<version>-win-x64.zip`（自包含 .NET 8 运行时，无需预装 SDK）：

- 双击安装后自动在系统托盘常驻运行，左键打开主统计窗口，右键可切换任务栏内嵌条 / 桌面悬浮条或一键打开 `app.keytrace.me`。
- 支持静默检查更新与一键升级，也支持在设置中配置开机静默自启与忽略进程列表。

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
- `webPracticeUrl`：配套网页训练器地址（默认指向 `https://app.keytrace.me`，也可设为自部署的 **[keytrace-web](https://github.com/428581985-cyber/keytrace-web)** 地址）。

## 许可

[MIT](LICENSE)（第三方数据与思路署名见 [NOTICE](NOTICE)）。可选配套网页项目 [keytrace-web](https://github.com/428581985-cyber/keytrace-web) 为独立仓库，采用 AGPL-3.0 许可。
