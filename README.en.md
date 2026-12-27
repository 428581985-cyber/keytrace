# <img src="assets/keytrace.svg" alt="KeyTrace" width="32" height="32" align="absmiddle" /> KeyTrace

> **Local-first global keystroke telemetry & typo-attribution engine for Windows** — captures real-world typing with Raw Input and UI Automation diffs, separates motor slips from structural rewording, and generates targeted drills completely offline.

[简体中文](README.md) · **English** · 🌐 **[Official Website (keytrace.me)](https://keytrace.me)** · ⚡ **[Practice Online (app.keytrace.me)](https://app.keytrace.me)** · 💬 **[Issues](https://github.com/428581985-cyber/keytrace/issues)**

[![Website](https://img.shields.io/badge/Website-keytrace.me-10b981.svg)](https://keytrace.me)
[![Online App](https://img.shields.io/badge/Practice%20Online-app.keytrace.me-059669.svg)](https://app.keytrace.me)
[![CI](https://github.com/428581985-cyber/keytrace/actions/workflows/ci.yml/badge.svg)](https://github.com/428581985-cyber/keytrace/actions/workflows/ci.yml)
[![Release](https://github.com/428581985-cyber/keytrace/actions/workflows/release.yml/badge.svg)](https://github.com/428581985-cyber/keytrace/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6.svg)](#installation)
[![Local-First](https://img.shields.io/badge/Privacy-100%25%20Local%20JSONL-teal.svg)](#privacy--security-disclosure)
[![Web Companion](https://img.shields.io/badge/Suite-KeyTrace%20Web%20(AGPL--3.0)-blue.svg)](https://github.com/428581985-cyber/keytrace-web)

<p align="center">
  <a href="https://www.bilibili.com/video/BV1vhS7zUECh/">
    <img src="assets/keytrace-video.webp" width="680" alt="How everyday typing shapes your next practice session" />
  </a><br />
  <a href="https://www.bilibili.com/video/BV1vhS7zUECh/">▶ Watch the KeyTrace Official Film on Bilibili (1:28, Chinese text)</a> · <a href="https://keytrace.me/">Play directly on keytrace.me</a>
</p>

> [!TIP]
> **Looking for the full interactive web typing trainer + collector in one click?**
> Install **[KeyTrace Suite](https://github.com/428581985-cyber/keytrace-web)** (`KeyTrace` + `KeyTrace Web` bundled together with zero double setup):
> ```powershell
> irm https://raw.githubusercontent.com/428581985-cyber/keytrace-web/main/scripts/install-suite.ps1 | iex
> ```
> Or keep reading below if you only want the lightweight standalone Windows desktop collector, CLI analyzer, and zero-dependency HTML reports.

> [!IMPORTANT]
> **Privacy & Security Disclosure**
> 1. **100% Local Storage, Zero Network Uploads**: Every keystroke and committed snippet stays strictly on your local disk (`%USERPROFILE%\.keytrace\`). KeyTrace never telephones home, never opens outbound sockets, disables autostart by default, ships a built-in password-manager/banking exclusion list, and supports keycode-only capture (`--no-text` / `"captureText": false`).
> 2. **Antivirus False-Positive Notice**: Because global Raw Input + UIA reading resembles keylogger heuristics, antivirus scanners may flag unsigned binaries. The complete C# source is auditable and builds reproducibly from source.

---

## Live Floating HUD & Attribution Demo

<p align="center">
  <img src="assets/demo-mini-hud.gif" alt="KeyTrace Floating Mini HUD live typo, thinking-pause, and rewording attribution demo" width="840" />
</p>

> Live floating HUD capturing real-world Notepad typing: highlights genuine slips (`错词「keytrace」R→A`), filters thinking pauses (`停顿 3.1s · 改措辞`) and multi-backspace edits (`连删 9 次 · 改措辞`), and returns to `✓ 流畅` without polluting weak-key stats.

| Paired Web Trainer · Chinese Shuangpin | Paired Web Trainer · English (IME-Bypassed) |
| :---: | :---: |
| ![KeyTrace Web Shuangpin Demo](assets/demo-zh-practice.webp) | ![KeyTrace Web English Demo](assets/demo-en-practice.webp) |

> Paired adaptive web trainer (`app.keytrace.me` / KeyTrace Suite): real-time Shuangpin initials/finals targeting, IME-bypassed English practice, and background daily telemetry sync.

## Why KeyTrace Exists

Synthetic typing trainers (like `keybr.com` and typing speed tests) only observe you inside short, clean practice prompts. They miss what actually slows you down across 8 hours of IDE coding, chat, and Chinese Shuangpin/Pinyin prose:

- Backspaces consumed by awkward bracket/symbol chords (`{` vs `[`, `_`, `=>`)
- Heavy-tail hesitation spikes right before unfamiliar Pinyin syllables
- Candidate selection mistakes vs. genuine motor key misses in Chinese IMEs

**KeyTrace is 100% self-contained** — bundling a native Win32/tray real-time telemetry window, daily JSONL event rotation, confirmed-typo attribution, CLI exporters, a single-file offline HTML analytics dashboard, and a single-file adaptive Shuangpin drill page. When paired with **[keytrace-web](https://github.com/428581985-cyber/keytrace-web)** (via `config.json` `webPracticeUrl` or **KeyTrace Suite**), real daily bottlenecks drive your browser lessons automatically.

---

## Scientific Attribution Highlights

Most keystroke loggers corrupt metrics by treating every `Backspace` as a finger typo and averaging heavy-tailed timings. KeyTrace implements empirical HCI safeguards (documented in [`docs/stats-schema.md`](docs/stats-schema.md)):

- **Individualized Inputlog Pause Threshold**: Caps per-key pause gates at $\min(\text{keyMedian} \times 3,\ \text{globalP50} \times 2)$ (inspired by Leijten & Van Waes, 2013) so structural thinking pauses on `Tab`/`Enter`/`;` are separated from motor errors.
- **Confirmed-Correction Gate**: Splits confirmed replacement typos (`typos`) from unreplaced deletions (`typosUnreplaced`, such as typing `{` and deleting it while refactoring) and chained `collateral` deletions.
- **Chinese Two-Layer Attribution**: Uses IME composition states (`comp`) + Windows registry Shuangpin detection (`ImeConfig` for built-in & custom DoublePinyin schemes) to separate **Pinyin motor slips** from **candidate-selection errors** (empty-buffer backspace within `3 s` of Hanzi commit).
- **Bulk-Commit & Synthetic Filtering**: Rejects multi-character pastes (`keys == 0`), IDE autocomplete insertions (`printable > keys`), keyboard shortcuts, password managers, and `keybd_event` synthetic inputs (`sc == 0`).
- **Blind Gold-Label Calibration (`keytrace label`)**: Generates unlabeled human-annotation CSVs alongside a hidden machine-judgment key so precision (`>= 0.8`) and recall (`>= 0.7`) can be audited without confirmation bias.

---

## Installation

### Download Standalone Release (Windows x64)

Download `KeyTrace-<version>-win-x64.zip` and `SHA256SUMS.txt` from [Releases](https://github.com/428581985-cyber/keytrace/releases) (single self-contained .NET 8 executable with embedded Hanzi lexicon and icons — no .NET SDK required):

```powershell
Get-FileHash .\KeyTrace-v0.1.0-win-x64.zip -Algorithm SHA256
```

- Run `keytrace run` to start tray collection (left-click opens real-time hourly histogram window; right-click opens offline HTML dashboard; `Ctrl+Alt+P` pauses anytime).
- Optionally run `scripts\install-task.bat` to register an elevated startup task (captures elevated/Admin windows).

### Package Locally From Source

Requirements: Windows + [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet build -c Release
dotnet run --project tests/KeyTrace.Tests -c Release
powershell -ExecutionPolicy Bypass -File scripts/package-release.ps1 -Version v0.1.0
```

---

## CLI Quick Reference

```bash
keytrace run                         # Tray daemon + global hotkey (Ctrl+Alt+P pause)
keytrace ui                          # Open/focus live desktop telemetry window
keytrace pause | resume | stop

keytrace stats                       # Last 7 days -> ~/.keytrace/stats.json + typos.jsonl
keytrace stats --since all           # Full local history
keytrace stats --acc-threshold 95    # Enforce accuracy guardrail alert

keytrace label                       # Export blind calibration sheet (human vs machine key)
keytrace export --format csv         # UTF-8 CSV per-key report (also: keybr | json)

keytrace words                       # Targeted Chinese Shuangpin weak-key practice strings
keytrace words --lang sym            # Targeted programming symbol strings

keytrace dashboard                   # Single-file zero-dependency HTML report (report.html)
keytrace drill                       # Single-file adaptive Shuangpin drill (drill.html)
keytrace drill --record result.json  # Feed drill outcomes back into adaptive selection
```

---

## Configuration (`%USERPROFILE%\.keytrace\config.json`)

Optional; falls back safely to defaults when omitted:

```json
{
  "showMiniHud": false,
  "captureText": true,
  "imeOverride": null,
  "extraExclusions": [],
  "webPracticeUrl": null
}
```

- `webPracticeUrl`: Optional companion trainer URL (e.g., `http://localhost:3000` when paired with **[keytrace-web](https://github.com/428581985-cyber/keytrace-web)** — auto-configured by KeyTrace Suite).

---

## Documentation & AI Agent Index

- [Agent & RAG Index (`llms.txt`)](llms.txt)
- [Event Log Schema (`docs/event-schema.md`)](docs/event-schema.md)
- [Attribution & Statistics Spec (`docs/stats-schema.md`)](docs/stats-schema.md)
- [Practice Material Generation (`docs/practice-materials.md`)](docs/practice-materials.md)
- [App Compatibility Matrix (`docs/app-matrix.md`)](docs/app-matrix.md)

## License

- **KeyTrace**: [MIT License](LICENSE) (third-party attributions in [NOTICE](NOTICE)).
- **KeyTrace Web** (companion web trainer): [428581985-cyber/keytrace-web](https://github.com/428581985-cyber/keytrace-web) is an independent repository licensed under **GNU AGPL-3.0**.
