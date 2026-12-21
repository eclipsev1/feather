<p align="center">
  <img src="reference/screens/banner.png" width="100%" alt="Feather — Local-first Windows desktop agent with Listening and gradient Ultrafast modes" />
</p>

<p align="center">
  <strong>A fast, local-first personal desktop assistant for Windows.</strong><br />
  Talk or type naturally — Feather sees your screen, clicks and types across any app, and keeps everything on your PC by default.
</p>

<p align="center">
  <a href="#install"><b>Install</b></a> &nbsp;·&nbsp;
  <a href="#ultrafast-mode"><b>Ultrafast Mode</b></a> &nbsp;·&nbsp;
  <a href="#how-it-works"><b>How It Works</b></a> &nbsp;·&nbsp;
  <a href="#things-to-try"><b>Examples</b></a> &nbsp;·&nbsp;
  <a href="#controls--safety"><b>Safety</b></a> &nbsp;·&nbsp;
  <a href="#optional-backends"><b>Config</b></a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Status-Early%20Beta-F59E0B?style=flat-square" alt="Early Beta" />
  <img src="https://img.shields.io/badge/Windows-10%2F11%20x64-0078D6?style=flat-square&logo=windows&logoColor=white" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 9" />
  <img src="https://img.shields.io/badge/Default-100%25%20Local-2EA043?style=flat-square" alt="Local-First" />
  <img src="https://img.shields.io/badge/License-MIT-3B82F6?style=flat-square" alt="MIT License" />
</p>

> **Early Beta:** Feather is in an **extremely early beta**. Bugs, rough edges, and occasional speech mishears are expected and are being actively fixed.

---

## Why Feather?

Feather sits quietly at the top of your screen as a sleek floating bar. Instead of brittle per-app scripts or mandatory cloud APIs, it combines **Windows UI Automation**, **smart StartApps launching**, **local dual-engine speech recognition**, **live vision**, and **fast keyboard/mouse reflexes** to control any desktop app or game.

- **Local-first by default.** Speech recognition (Parakeet v2 + Silero VAD + optional local GPU Whisper), memory, OCR, and Ollama vision all stay on your PC with zero telemetry. External backends are strictly opt-in.
- **No robot voice.** Replies appear on a minimal, text-only card directly below the floating bar — clean, quiet, and readable without clipping.
- **Works across any app.** Launches installed apps dynamically via StartApps (including multi-word and slightly misheard names), resolves controls via Set-of-Mark + UI Automation, controls exact per-app audio via CoreAudio, and handles video seeking and browser tabs directly.
- **Built for instant takeover.** Say `"stop"` to cancel just the active task, `"stop working"` to pause, press `Esc` twice as a hardware kill switch, or just move your mouse / hit a key.

---

## Ultrafast Mode

Say **"turn on ultrafast mode"**, **"ultrafast mode"**, or **"as fast as you can"** *(legacy `"lightning mode"` voice triggers still work as aliases)* — even in the middle of an active task — and Feather shifts into an animated cyan → violet → gold gradient (`bar`, `border`, `droplet`, `meter`, `card`, and `corner aura`) while cutting local pacing across every loop:

| Mode | Visual Bar | Sliding-Grid Bursts | Action & Key Delays | Vision Frames |
| :--- | :--- | :--- | :--- | :--- |
| **Normal** | Pearl-blue on charcoal (`Listening`) | Up to `20` moves (`6` conditional), `[48, 72, 96] ms` poll | `45–85 ms` settle, `60–120 ms` glide | `1024 px q=78` (`512 q=60` arrows) |
| **Ultrafast** | Animated cyan → violet → gold gradient (`Ultrafast`) + shimmer | Up to **`90`** moves (`16` conditional), **`[10, 18, 28] ms`** poll | **`10–22 ms`** settle, **`18–35 ms`** glide | **`768 px q=66`** (`480 q=54` arrows) |

<sub>Cloud planner round-trips (when opted in) still set the external TTFT floor, while local reflexes, Parakeet `0 ms` fast-paths, and grid bursts run dramatically faster.</sub>

---

## Things to try

Speak normally or click the Feather droplet to type quietly:

| Say or type | What Feather does |
| :--- | :--- |
| `"Open Notepad and type hello"` | Launches the app and types directly inside it |
| `"Open <installed app>"` | Searches taskbar/StartApps dynamically with fuzzy & compound matching |
| `"Type it in there"` / `"Type in <site>"` | Targets the right input box visually instead of typing literally |
| `"Turn volume to 10%"` / `"Mute this app"` | Sets master or active-app audio directly via CoreAudio |
| `"Skip halfway in the video"` | Seeks via progress bar or player shortcuts instead of refusing |
| `"Play this game until score reaches 500, then stop"` | Runs fast local `Continuous` bursts and checks the visible goal |
| `"What's on my screen right now?"` | Reads exact UI labels + a crisp screenshot and answers briefly |
| `"Turn on ultrafast mode"` / `"Normal speed"` | Flips gradient high-speed mode on or off without dropping your task |

---

## How it works

```mermaid
flowchart LR
  Input["Voice / Typed Input"] --> ASR["Parakeet v2 + Silero VAD\n+ Local Whisper"]
  ASR --> Brain["Brain Router\n(Fuzzy Cleanup & Smart Stop)"]
  Brain --> Fast["Fast Paths\nStartApps · CoreAudio · Shortcuts"]
  Brain --> Loop["Steerable AgentLoop\n(Command / Goal / Continuous)"]
  Loop --> Perc["UIA Elements + Set-of-Mark\n+ OCR / Tile Reader"]
  Perc --> Plan["Ollama Vision (Default)\nor Opt-in External Planner"]
  Fast --> Act["SendInput + UIA Invoke\n+ Floating HUD Card"]
  Plan --> Act
```

---

## Install

### Requirements

- **Windows 10 or 11 (x64, build 19041+)**
- **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)**
- **[Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)** (pre-installed on most Windows 11 PCs)
- **[Ollama](https://ollama.com)** running locally on `http://127.0.0.1:11434`
- **Recommended GPU:** ~8 GB VRAM if running local vision + GPU Whisper + Dexter-1 together (CPU fallback works, just slower)

### Quick start

```powershell
# 1. Clone the repository
git clone https://github.com/eclipsev1/feather.git
cd feather

# 2. Download default local models (plus optional GPU Whisper / Dexter paths)
powershell -ExecutionPolicy Bypass -File scripts\fetch-models.ps1

# 3. Build Release
dotnet build Lightning.csproj -c Release

# 4. Run self-tests (logic, UIA, tile reader, ASR, safety guards)
Start-Process -Wait -PassThru -NoNewWindow `
  .\bin\Release\net9.0-windows10.0.19041.0\Feather.exe "--self-test"

# 5. Launch Feather
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe
```

On first launch, Feather asks: **"Allow Feather to record your screen?"**. Click **Allow** (optionally **Remember my choice**). Reset that choice anytime with:

```powershell
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe --reset-screen-consent
```

<details>
<summary>Preview the Settings Launcher</summary>
<br />
<p align="center">
  <img src="reference/screens/launcher.png" width="320" alt="Feather settings launcher" />
</p>
</details>

---

## Controls & Safety

| Action | How |
| :--- | :--- |
| Cancel current task (stay listening) | Say **"stop"**, **"stop playing"**, or **"cancel"** *(conditional goals like `"stop when score reaches 500"` pass through)* |
| Pause listening / kill switch | Say **"stop working"**, **"stop listening"**, or **"bye"** — or press **`Esc` twice** anywhere |
| Take back control immediately | Move your mouse or press a key (`WM_INPUT` physical-input check) |
| Type a command quietly | Click the Feather droplet |
| Open settings / launcher | Right-click the floating bar |
| Approve / deny a risky click | Say **"confirm"** or **"cancel"** within 30 s (auto-cancels if window changes) |

Feather excludes its own HUD from screen captures (`SetWindowDisplayAffinity`), redacts secrets/keys/Luhn card numbers from UI labels before sending context to any model (`PrivacyRedactor`), blocks unrequested Close/Reset/New Game/Restore clicks, and keeps screenshots and audio local unless you explicitly opt into an external backend.

---

## Optional Backends

Default setup is **100% local Ollama + local ASR**. Override any component with environment variables:

<details>
<summary>Show all environment variables</summary>

| Variable | Purpose |
| :--- | :--- |
| `FEATHER_VISION_MODEL` / `FEATHER_PLANNER_MODEL` | Override local Ollama model tags |
| `FEATHER_CODEX=1` | Opt-in read-only Codex Desktop app-server planner (`FEATHER_CODEX_MODEL`, `FEATHER_CODEX_EFFORT`) |
| `FEATHER_EXTERNAL_CONTINUOUS=1` / `FEATHER_EXTERNAL_LIVE=1` | Allow continuous loops or live Q&A to use the configured external planner |
| `FEATHER_PLANNER_KEY` / `FEATHER_PLANNER_URL` / `FEATHER_PLANNER_API_MODEL` | Opt-in OpenAI-compatible planner endpoint (falls back to Ollama on error/timeout) |
| `FEATHER_SILERO_VAD=0` | Disable Silero VAD (on by default for tighter speech endpoints) |
| `FEATHER_LOCAL_WHISPER=0` | Disable local `whisper-server.exe` GPU backend |
| `FEATHER_ASR_PROMPT` | Override the local ASR vocabulary hint |
| `FEATHER_DEXTER=0` / `FEATHER_DEXTER_VARIANT=q8\|fp16` | Toggle or select the optional Dexter-1 closed-loop pointer worker |
| `FEATHER_GROQ=1` | Opt-in Groq Whisper fallback (`GROQ_API_KEY` or `%LOCALAPPDATA%\Lightning\groq.key`) |
| `FEATHER_EARLYBIRD=1` | Opt-in MIT `Earlybird-29M` streaming local STT hybrid (`models/earlybird`) |
| `FEATHER_SWOOPLET=1` | Opt-in local GPU `Swooplet-Omni-2B` HTTP client via `llama-server.exe` (`FEATHER_SWOOPLET_WARM`, `ROUTE`, `CLOSEUP`, `ONLY`) |
| `FEATHER_ECHO=1` | Opt-in local `EchoVisionClient` HTTP bridge (weights not bundled) |
| `FEATHER_CDP=1` | Opt-in Chrome DevTools Protocol browser control (`127.0.0.1:9222`) |
| `FEATHER_PREFER_FIREWORKS=1` / `FEATHER_PREFER_OPENROUTER=1` | Opt-in external planner routing (env-provided API keys only) |
| `FEATHER_PARAKEET_V3=1` | Switch from English-only `parakeet-tdt-v2` to 25-language `v3` |
| `--mcp` | Launch Feather's stdio MCP server (`FeatherMcpServer.cs`) |

</details>

---

## Troubleshooting

- **Cannot capture screen:** Run `Feather.exe --reset-screen-consent` and click **Allow**.
- **Bar does not appear:** Confirm **Microsoft Edge WebView2 Runtime** is installed (Feather falls back to its native badge automatically).
- **No model reply:** Check Ollama is running on `http://127.0.0.1:11434` and models were pulled via `scripts\fetch-models.ps1`.
- **Logs & local state:** `%LOCALAPPDATA%\Lightning\` (`lightning.log`, `memory.json`, `screen-consent.txt`). Delete that folder anytime to reset cleanly.

---

## Project Layout

| Path | Responsibility |
| :--- | :--- |
| `src/Brain.cs`, `src/AgentLoop.cs` | Voice/text router, smart stop, local reflexes, steerable desktop loop, safety guards |
| `src/Actions.cs`, `src/FuzzyCommands.cs` | Input dispatch, CoreAudio volume/mute, dynamic StartApps fuzzy matching, stutter cleanup |
| `src/SherpaAsr.cs`, `src/WhisperServer.cs`, `src/SoundFeed.cs` | Mic capture, Silero VAD, Parakeet v2 + local GPU Whisper fusion |
| `src/UiaBridge.cs`, `src/TargetResolver.cs`, `src/PrivacyRedactor.cs` | UI Automation indexing, late-bound label/anchor resolver, secret/PII redaction |
| `src/VisualTileReader.cs`, `src/TilePlayer.cs`, `src/DexterClient.cs` | Generic 4×4 board reader, expectimax burst engine, optional Dexter-1 worker |
| `src/Live.cs`, `src/FastStatus.cs`, `src/Model.cs`, `src/CodexClient.cs` | Live screen Q&A, OCR shortcut, Ollama & opt-in external planner bridges |
| `src/FeatherWidget.cs`, `src/ListeningBadge.cs`, `src/AnnotationBoard.cs` | Floating capsule bar, native fallback, minimal text-only card, gradient Ultrafast visuals |
| `src/PrivacyAppPolicy.cs`, `src/CdpBrowserClient.cs`, `src/FeatherMcpServer.cs` | Cloud privacy shield, opt-in CDP browser control, stdio MCP server |
| `src/SwoopletClient.cs`, `src/EchoVisionClient.cs`, `src/Earlybird/` | Opt-in local GPU HTTP vision clients & MIT Earlybird streaming STT |
| `src/Memory.cs`, `src/MemorySkill.cs` | Local episodic, semantic, and prospective memory |
| `scripts/`, `ui/` | Model fetch script, Dexter-1 worker, Feather SVG/PNG/ICO assets & WebView2 overlay |

---

## Contributing & License

Bug reports, reproducible logs, and pull requests are welcome while Feather is in early beta. Please keep external backends opt-in and preserve the local-first default.

Released under the **MIT License** for Feather's source code, scripts, and UI assets — see [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md). Downloaded models carry their own licenses.
