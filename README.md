<p align="center">
  <img src="reference/screens/banner.png" width="100%" alt="Feather - Local-first Windows desktop agent with Listening and OG Gold Ultrafast modes" />
</p>

<p align="center">
  <strong>A fast, local-first desktop agent for Windows.</strong><br />
  Talk or type naturally. Feather sees your screen, clicks and types across any app or canvas, and keeps everything on your PC by default.
</p>

<p align="center">
  <a href="#install"><b>Install</b></a> &nbsp;&middot;&nbsp;
  <a href="#benchmarks"><b>Benchmarks</b></a> &nbsp;&middot;&nbsp;
  <a href="#ultrafast-mode"><b>Ultrafast</b></a> &nbsp;&middot;&nbsp;
  <a href="#architecture"><b>Architecture</b></a> &nbsp;&middot;&nbsp;
  <a href="#safety--privacy"><b>Safety</b></a> &nbsp;&middot;&nbsp;
  <a href="#optional-backends"><b>Backends</b></a> &nbsp;&middot;&nbsp;
  <a href="CHANGELOG.md"><b>Changelog</b></a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Status-Early%20Beta-F59E0B?style=flat-square" alt="Early Beta" />
  <img src="https://img.shields.io/badge/Windows-10%2F11%20x64-0078D6?style=flat-square&logo=windows&logoColor=white" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 9" />
  <img src="https://img.shields.io/badge/Default-100%25%20Local-2EA043?style=flat-square" alt="Local-First" />
  <img src="https://img.shields.io/badge/MCP-Stdio%20Server-0EA5E9?style=flat-square" alt="MCP Server" />
  <img src="https://img.shields.io/badge/License-MIT-3B82F6?style=flat-square" alt="MIT License" />
</p>

> **Early Beta:** Feather is under active development. Bugs, rough edges, and occasional speech mishears still happen and are fixed from real desktop logs.

---

## Why Feather?

Most desktop agents rely on fragile browser-only DOM hacks, mandatory cloud APIs, or sluggish screenshot loops. Feather is built natively for Windows on `.NET 9`, combining **UI Automation**, **DXGI Desktop Duplication**, **0-VRAM WinRT OCR**, **local dual-engine voice**, and **fast keyboard/mouse reflexes** so it works across any native app, Electron window, browser tab, or pure HTML5 canvas.

- **Local-first with zero telemetry.** Voice recognition (`Parakeet TDT v2` + `Silero VAD` + `SmartTurn v3.2` + optional local CUDA `whisper-server.exe`), memory, OCR, and Ollama vision stay on your machine. Cloud planners are strictly opt-in.
- **No hardcoded site or game rules.** Opens apps dynamically via Windows `StartApps`, switches/closes browser tabs by exact title scoring, reads tiny text with dual-view `inspect` crops and a `0-1000` 4-edge ruler, and guards map/pin clicks against open water generically.
- **Built for real-time speed and interruption.** Exact voice commands dispatch in **`0 ms`** via streaming Parakeet, `VisualTargetTracker` hits **`37.1 CPS`** on pure canvas targets, and saying `"stop"`, pressing `Esc` twice, or moving your mouse hands control right back.
- **Quiet, clean UI.** Replies render on a minimal floating card below the top bar. Feather hides itself from screen captures via `SetWindowDisplayAffinity` so it never clicks its own UI.

---

## Benchmarks

<p align="center">
  <img src="reference/screens/benchmarks.png" width="100%" alt="Feather measured desktop benchmarks: 37.1 CPS tracker, 0 ms Parakeet fast-path, 57-61% prompt cache hit rate, 0 VRAM WinRT OCR" />
</p>

| Workload | Result | Notes |
| :--- | :--- | :--- |
| Pure canvas reaction grid (`VisualTargetTracker`) | **37.1 CPS** (`371` clicks in `10.0s`, `41 ms` max gap) | DXGI capture, zero DOM/UIA cheats, zero freezes |
| Exact local voice commands (`Parakeet`) | **`0 ms`** post-endpoint wait | Bypasses Whisper wait on clean exact phrases |
| Prompt cache hit rate (opt-in Fireworks) | **`57-61%`** (up from `31.8%`) | `prompt_cache_key` + stable append-only prefix |
| Viewport scene OCR (`OcrSnapper`) | **`0 VRAM`** (WinRT CPU) | Multi-script detection, `0-1000` coords, static banner demotion |
| Dynamic window focus (`FocusWindowByName`) | **`~44 ms` median** | `DWMWA_CLOAKED` aware, whole-word DeskDive scoring |

<sub>Measured locally on Windows 11 with a single 8 GB RTX-class GPU. See [CHANGELOG.md](CHANGELOG.md) for reproducible notes and `--self-test` checks.</sub>

---

## Ultrafast Mode

<p align="center">
  <img src="reference/screens/badge_listening.png" width="230" alt="Feather Listening mode pill" />
  &nbsp;&nbsp;&nbsp;
  <img src="reference/screens/badge_ultrafast.png" width="230" alt="Feather OG Gold Ultrafast mode pill" />
</p>

Say **"turn on ultrafast mode"**, **"ultrafast mode"**, or **"as fast as you can"** (legacy `"lightning mode"` voice triggers still work as aliases), even mid-task. Feather switches to its classic **warm gold Ultrafast palette** and cuts local pacing across every loop:

| Mode | Visual Bar | Sliding-Grid Bursts | Action & Key Delays | Vision Frames |
| :--- | :--- | :--- | :--- | :--- |
| **Normal** | Pearl-blue on charcoal (`Listening`) | Up to `20` moves (`6` conditional), `[48, 72, 96] ms` poll | `45-85 ms` settle, `60-120 ms` glide | `1024 px q=78` (`1280 px q=84` spatial) |
| **Ultrafast** | OG warm gold (`Ultrafast`) | Up to **`90`** moves (`16` conditional), **`[10, 18, 28] ms`** poll | **`10-22 ms`** settle, **`18-35 ms`** glide | `1024 px q=78` (`480 px q=54` arrows, `1280 px q=84` spatial) |

<sub>When opted into a cloud planner, external API TTFT still sets the per-turn floor, while local reflexes, Parakeet `0 ms` fast-paths, and DXGI bursts execute locally.</sub>

---

## Architecture

```mermaid
flowchart LR
  Input["Voice / Typed Input"] --> ASR["Parakeet v2 + Silero VAD\nSmartTurn v3.2 + Local GPU Whisper"]
  ASR --> Brain["Brain Router\nFuzzy Cleanup · Echo/Bleed Gate"]
  Brain --> Fast["Local Fast Paths\nStartApps · CoreAudio · Tabs · Shortcuts"]
  Brain --> Loop["Steerable AgentLoop\nCommand / Goal / Continuous"]
  Loop --> Perc["DXGI + UIA + Set-of-Mark\n0-VRAM OCR + AtlasLayout + ScrollMatch"]
  Perc --> Ground["Native-Crop Grounding\nSwooplet-Omni-2B (optional)"]
  Perc --> Plan["Ollama Vision (Default)\nor Opt-in External Planner"]
  Fast --> Act["SendInput + UIA Invoke\n+ Floating HUD Card"]
  Ground --> Act
  Plan --> Act
```

### What's new in `0.5.0`
- **0-VRAM scene OCR with static-banner demotion (`OcrSnapper.cs`):** Reads signs, dense tables, non-Latin scripts, and map labels with `0-1000` coordinates. Repeated static banners/ads/footers sitting in the same spot across 3+ frames are demoted automatically so fresh labels float to the top.
- **Dual-view `inspect` + `0-1000` ruler anchor (`AgentLoop.cs`):** Sends a full-screen 4-edge yellow ruler image plus a tight native-res closeup crop in one turn, with `XyRescaled` warnings if a planner ever drifts into `1280x720` pixel coordinates.
- **Delta-atlas & `<1 ms` scroll checks (`AtlasLayout.cs`, `ScrollMatch.cs`, `ScreenInsights.cs`):** Shelf-packed multi-region change crops, row-signature scroll verification, duplicate-control peer hints, and horizontal/vertical oscillation guards.
- **Resilient search & geocoding (`Knowledge.cs`):** Wikipedia Search fallback when DuckDuckGo challenges, plus English Komoot Photon geocoding with country codes and bounding-box zoom hints.
- **Cleaner audio & accuracy guards (`SherpaAsr.cs`, `Brain.cs`, `Actions.cs`, `UiaBridge.cs`):** Softer `TrimDeadAir` clipping, `OpenX` jammed-word fusion, whole-word focus matching (`Wordle` never grabs `Word`), bare `"pause"` media control (never mutes the mic), and exact site-suffix browser tab scoring.

Full release history is in [CHANGELOG.md](CHANGELOG.md).

---

## Things to try

Speak naturally or click the Feather droplet to type quietly:

| Say or type | What Feather does |
| :--- | :--- |
| `"Open Notepad and type hello"` | Launches the app and types directly inside it |
| `"Open Brave"` / `"Open X"` | Focuses running windows or matching browser tabs before checking StartApps |
| `"Close the YouTube tab"` | Closes the matching tab directly via UIA without killing the browser |
| `"Turn volume to 10%"` / `"Mute this app"` | Controls master or active-app audio directly via CoreAudio |
| `"Skip halfway in the video"` | Seeks via progress bar or player shortcuts |
| `"Click every blue square"` | Runs `VisualTargetTracker` over DXGI at up to `37.1 CPS` |
| `"Play this game until score reaches 500"` | Runs `Continuous` bursts with visible stop-condition checking |
| `"What's on my screen right now?"` | Combines UI labels + OCR + live frame into a concise answer |
| `"Turn on ultrafast mode"` / `"Normal speed"` | Toggles OG Gold Ultrafast pacing without dropping your task |

---

## Install

### Requirements

- **Windows 10 or 11 (x64, build 19041+)**
- **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)**
- **[Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)** (pre-installed on most Windows 11 PCs)
- **[Ollama](https://ollama.com)** on `http://127.0.0.1:11434` (default local backend)
- **Recommended GPU:** ~8 GB VRAM if running local vision + GPU Whisper + Swooplet together

### Quick start

```powershell
# 1. Clone the repository
git clone https://github.com/eclipsev1/feather.git
cd feather

# 2. Download local speech/vision models
powershell -ExecutionPolicy Bypass -File scripts\fetch-models.ps1

# 3. Build Release
dotnet build Lightning.csproj -c Release

# 4. Run deterministic self-tests (routing, UIA, OCR, ASR, safety guards)
$env:FEATHER_LOCAL_WHISPER = "0"
Start-Process -Wait -PassThru -NoNewWindow `
  .\bin\Release\net9.0-windows10.0.19041.0\Feather.exe "--self-test"

# 5. Launch Feather
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe
```

<sub>Note: the project file (`Lightning.csproj`), root namespace, and `%LOCALAPPDATA%\Lightning\` config folder retain the original internal name for backwards compatibility with existing installs and scripts.</sub>

First launch shows a screen-capture consent prompt (**Allow**, optional **Remember my choice**). Reset anytime with `Feather.exe --reset-screen-consent`.

<details>
<summary>Preview the Settings Launcher</summary>
<br />
<p align="center">
  <img src="reference/screens/launcher.png" width="320" alt="Feather settings launcher showing Ultrafast mode" />
</p>
</details>

---

## Safety & Privacy

| Action | How |
| :--- | :--- |
| Cancel active task (keep listening) | Say **"stop"**, **"stop playing"**, or **"cancel"** *(conditional goals like `"stop when score reaches 500"` pass through)* |
| Pause listening / instant kill switch | Say **"pause listening"**, **"stop working"**, or **"bye"** - or press **`Esc` twice** anywhere |
| Instant human takeover | Move your mouse or press a key (`WM_INPUT` physical-input interrupt) |
| Risky-click approval | Say **"confirm"** or **"cancel"** within 30 s (auto-cancels if the foreground window changes) |
| Type quietly / open settings | Click the Feather droplet / right-click the floating bar |

- **Secret & PII redaction:** `PrivacyRedactor` strips API keys, tokens, and Luhn-valid card numbers from UI labels before anything reaches a model.
- **Privacy Shield:** `PrivacyAppPolicy` withholds screenshots and UI trees when sensitive apps are focused.
- **Click & tab guardrails:** Blocks unrequested close/reset/new-game popups, guards `TabItem` vs `Sign in` false positives, checks `ShouldCheckWaterPin` on map clicks, and keeps `Feather` invisible in captures (`SetWindowDisplayAffinity`).

---

## Optional Backends

Default setup is **100% local Ollama + local ASR**. Cloud backends are strictly opt-in:

**Works with:** **Fireworks AI (best)**, OpenRouter, Claude/Codex CLIs, or local models via Ollama.

<details>
<summary>Show environment variables</summary>

| Variable | Purpose |
| :--- | :--- |
| `FEATHER_VISION_MODEL` / `FEATHER_PLANNER_MODEL` | Override local Ollama model tags |
| `FEATHER_PREFER_FIREWORKS=1` / `FEATHER_PREFER_OPENROUTER=1` | Opt-in external planner routing (env API key only; **Fireworks AI** recommended) |
| `FEATHER_PLANNER_KEY` / `FEATHER_PLANNER_URL` / `FEATHER_PLANNER_API_MODEL` | Custom OpenAI-compatible planner endpoint (falls back to Ollama on error/timeout) |
| `FEATHER_CODEX=1` | Opt-in read-only Codex Desktop app-server planner (`FEATHER_CODEX_MODEL`, `FEATHER_CODEX_EFFORT`) |
| `FEATHER_EXTERNAL_CONTINUOUS=1` / `FEATHER_EXTERNAL_LIVE=1` | Allow continuous loops or live Q&A on the opted-in external planner |
| `FEATHER_LOCAL_WHISPER=0` | Disable local CUDA `whisper-server.exe` |
| `FEATHER_SILERO_VAD=0` | Disable Silero VAD speech endpointing |
| `FEATHER_PARAKEET_V3=1` | Switch from English `parakeet-tdt-v2` to 25-language `v3` |
| `FEATHER_ASR_PROMPT` | Override local ASR vocabulary hint |
| `FEATHER_SWOOPLET=1` | Opt-in local GPU `Swooplet-Omni-2B` HTTP client via `llama-server.exe` (`FEATHER_SWOOPLET_WARM`, `ROUTE`, `CLOSEUP`, `ONLY`) |
| `FEATHER_ECHO=1` | Opt-in local `EchoVisionClient` HTTP bridge (weights not bundled) |
| `FEATHER_EARLYBIRD=1` | Opt-in MIT `Earlybird-29M` streaming local STT hybrid (`models/earlybird`) |
| `FEATHER_DEXTER=0` / `FEATHER_DEXTER_VARIANT=q8\|fp16` | Toggle/select optional Dexter-1 closed-loop pointer worker |
| `FEATHER_CDP=1` | Opt-in Chrome DevTools Protocol browser bridge (`127.0.0.1:9222`) |
| `--mcp` | Run Feather as a stdio MCP server (`src/FeatherMcpServer.cs`) |

</details>

---

## Project Layout

| Path | Responsibility |
| :--- | :--- |
| `src/Brain.cs`, `src/AgentLoop.cs` | Voice/text router, smart stop, local reflexes, steerable loop, ruler & safety guards |
| `src/Actions.cs`, `src/FuzzyCommands.cs` | `SendInput`, CoreAudio volume/mute, StartApps fuzzy launcher, whole-word focus scoring |
| `src/SherpaAsr.cs`, `src/WhisperServer.cs`, `src/SmartTurnGate.cs` | Local mic capture, Silero VAD, Parakeet v2 + CUDA Whisper fusion, SmartTurn v3.2 |
| `src/OcrSnapper.cs`, `src/AtlasLayout.cs`, `src/ScrollMatch.cs`, `src/ScreenInsights.cs` | 0-VRAM WinRT OCR, delta-atlas crops, row-signature scroll check, peer/oscillation notes |
| `src/UiaBridge.cs`, `src/TargetResolver.cs`, `src/Knowledge.cs` | UI Automation lane, tab matching, Wikipedia/Photon geocoding & place lookup |
| `src/VisualTargetTracker.cs`, `src/VisualTileReader.cs`, `src/TilePlayer.cs` | `37.1 CPS` DXGI tracker, generic 4x4 grid reader, expectimax burst engine |
| `src/Model.cs`, `src/Live.cs`, `src/SwoopletClient.cs`, `src/CodexClient.cs` | Ollama & opt-in external planners, prompt caching, local GPU native-crop grounding |
| `src/PrivacyRedactor.cs`, `src/PrivacyAppPolicy.cs`, `src/FeatherMcpServer.cs` | Secret/PII redaction, cloud privacy shield, stdio MCP server |
| `src/ConversationContext.cs`, `src/EchoMonitor.cs`, `src/LessonsStore.cs` | Call/media awareness, echo/bleed gating, 3-day per-app mistake memory |
| `src/FeatherWidget.cs`, `src/ListeningBadge.cs`, `src/AnnotationBoard.cs` | Floating capsule bar, native fallback, minimal reply cards, OG Gold Ultrafast visuals |
| `scripts/`, `ui/`, `reference/` | Model downloader, Dexter worker, SVG/PNG/ICO brand assets & WebView2 overlay |

---

## Credits & Open Source

Huge credit to **@roszianski** (`kenveroworks/benson`), **`Swooplet-Omni-2B`**, **NVIDIA Parakeet**, and **Fireworks AI (Nexus, @mzhuster)** for making fast local-first desktop agency possible. Additional MIT/Apache-2.0 code adaptations are documented in full in [NOTICE.md](NOTICE.md) (`BlinkDive`, `DeskDive`, `open-skydive`, `parachute`).

---

## Contributing & Sponsorship

Feather is MIT-licensed and actively maintained in the open. Issues, reproducible `lightning.log` snippets, benchmark runs, and PRs are welcome (please keep external backends opt-in and local-first by default).

If you build inference, coding agents, or open-source infrastructure and want to support desktop-agent evals, benchmark CI, or inference credits for Feather, open a discussion or issue on GitHub.

## License

Released under the **MIT License** for Feather's source code, scripts, and UI assets. See [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md). Downloaded models carry their own upstream licenses.
