<p align="center">
  <img src="ui/assets/App.png" width="96" height="96" alt="Feather logo" />
</p>

<h1 align="center">Feather</h1>

<p align="center">
  <strong>Fast, local-first personal desktop assistant for Windows.</strong><br />
  Talk or type naturally — Feather sees your screen, clicks and types across any app, and keeps your data on your PC by default.
</p>

> **Early Beta:** Feather is in an **extremely early beta**. Bugs, rough edges, and occasional mishears are expected and are being actively fixed.

<p align="center">
  <img src="https://img.shields.io/badge/Status-Early%20Beta-F59E0B?style=flat-square" alt="Early Beta" />
  <img src="https://img.shields.io/badge/Windows-10%2F11%20x64-0078D6?style=flat-square&logo=windows" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square&logo=dotnet" alt=".NET 9" />
  <img src="https://img.shields.io/badge/Default-Local--First-2EA043?style=flat-square" alt="Local-First" />
  <img src="https://img.shields.io/badge/License-MIT-blue?style=flat-square" alt="MIT License" />
</p>

<p align="center">
  <img src="reference/screens/badge_listening.png" width="380" alt="Feather listening bar" />
  &nbsp;
  <img src="reference/screens/badge_lightning.png" width="380" alt="Feather golden Lightning mode bar" />
</p>

## What Feather is

Feather is an open-source Windows desktop agent controlled by voice or text. It sits quietly at the top of your screen as a small floating orb, asks permission before recording your screen, and uses your apps directly through Windows UI Automation, keyboard shortcuts, and vision — without hardcoded per-site rules.

- **Local-first and private by default.** Speech recognition, memory, and screen inference run locally on your machine with zero telemetry. Cloud providers are strictly opt-in.
- **No robot voice.** Replies show cleanly on a compact card right beneath the orb.
- **General desktop control.** Works across browsers, chat apps, editors, settings, and games using live UI elements, vision, and fast local reflexes.
- **Instant takeover.** Press `Esc` twice to pause immediately, say **"stop"** to cancel just the active task while staying listening, or move your mouse / hit a key to take back control.

## Things to try

Speak normally or click the orb to type a command:

1. **"Open Notepad and type hello"** — launches the app and types directly into it.
2. **"Open a browser and go to the news"** — navigates inside the active browser instead of hijacking another window.
3. **"Type it in there"** — understands context from the previous turn and targets the right input box visually.
4. **"What's on my screen right now?"** — reads live UI labels plus a crisp screenshot and answers briefly under the orb.
5. **"Play this game until score reaches 1000, then stop"** — runs fast local bursts and stops cleanly when the visible goal is met.

Add **"lightning mode"**, **"turn on lightning mode"**, or **"as fast as you can"** to turn the entire bar golden and speed up local bursts, action delays, and loop pacing — even mid-task without canceling your current goal.

## Install

### Requirements

- **Windows 10 or 11 (x64, build 19041+)**
- **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)**
- **[Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)** (already pre-installed on most Windows 11 PCs)
- **[Ollama](https://ollama.com)** running on `http://127.0.0.1:11434`
- **Recommended GPU:** ~8 GB VRAM if running local vision + GPU Whisper + Dexter-1 together (CPU fallback works, just slower)

### Quick start

```powershell
# 1. Clone the repo
git clone https://github.com/eclipsev1/feather.git
cd feather

# 2. Download default local models (and see optional GPU ASR / Dexter paths)
powershell -ExecutionPolicy Bypass -File scripts\fetch-models.ps1

# 3. Build Release
dotnet build Lightning.csproj -c Release

# 4. Run self-checks (no hardware or network needed)
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe --self-test

# 5. Launch Feather
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe
```

On first launch, Feather displays a dark permission dialog: **"Allow Feather to record your screen?"**. Click **Allow** (optionally check **Remember my choice**), and Feather is ready. To show that prompt again later, run:

```powershell
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe --reset-screen-consent
```

## Controls & Safety

| Action | How |
| --- | --- |
| Stop current task | Say **"stop"** / **"stop playing"** / **"cancel"** (cancels only the active task and keeps listening; conditional goals like `"stop when score reaches 500"` pass through) |
| Pause listening / kill switch | Say **"stop working"** / **"stop listening"** / **"bye"**, or press **`Esc` twice** anywhere |
| Take back control mid-task | Move your mouse or press a key |
| Type a command quietly | Click the orb |
| Open menu / settings | Right-click the orb |
| Approve / deny a risky click | Click the card, say **"confirm"** / **"cancel"**, or wait 30 s for auto-cancel |
| Reset screen-recording choice | Launch with `--reset-screen-consent` |

Feather hides its own orb from screen captures (`SetWindowDisplayAffinity`), asks before high-risk actions, blocks unrequested Close/Reset/New Game/Restore popups, and never sends screenshots or mic audio anywhere unless you explicitly opt into an external backend.

## Optional backends & configuration

Default setup uses **100% local Ollama + local ASR**. You can optionally override any piece with environment variables:

<details>
<summary>Show all environment overrides</summary>

| Variable | Purpose |
| --- | --- |
| `FEATHER_VISION_MODEL` / `FEATHER_PLANNER_MODEL` | Override local Ollama model tags |
| `FEATHER_CODEX=1` | Optional read-only Codex Desktop app-server planner (`FEATHER_CODEX_MODEL`, `FEATHER_CODEX_EFFORT`) |
| `FEATHER_EXTERNAL_CONTINUOUS=1` / `FEATHER_EXTERNAL_LIVE=1` | Allow continuous agent loops or live Q&A to use the configured external planner |
| `FEATHER_PLANNER_KEY` / `FEATHER_PLANNER_URL` / `FEATHER_PLANNER_API_MODEL` | Optional OpenAI-compatible planner endpoint (falls back to local Ollama on error/timeout) |
| `FEATHER_SILERO_VAD=0` | Disable Silero VAD (enabled by default for tighter speech endpoints) |
| `FEATHER_LOCAL_WHISPER=0` | Disable local `whisper-server.exe` GPU backend |
| `FEATHER_ASR_PROMPT` | Override the local ASR vocabulary hint |
| `FEATHER_DEXTER=0` / `FEATHER_DEXTER_VARIANT=q8\|fp16` | Toggle or pick the optional Dexter-1 closed-loop pointer worker |
| `FEATHER_GROQ=1` | Opt-in Groq Whisper fallback (`GROQ_API_KEY` or `%LOCALAPPDATA%\Lightning\groq.key`) |

</details>

## Troubleshooting

- **Feather says it cannot capture the screen:** Run `Feather.exe --reset-screen-consent` and click **Allow**.
- **Orb does not appear:** Make sure Microsoft Edge WebView2 Runtime is installed. Feather automatically falls back to its native badge orb if WebView2 isn't ready yet.
- **No response from local model:** Verify Ollama is running (`http://127.0.0.1:11434`) and that your vision model was pulled by `scripts\fetch-models.ps1`.
- **Logs & local state:** Stored in `%LOCALAPPDATA%\Lightning\` (`lightning.log`, `memory.json`, `screen-consent.txt`). Delete that folder anytime to reset Feather cleanly.

## Project layout

| Path | What lives here |
| --- | --- |
| `src/Brain.cs`, `src/AgentLoop.cs` | Voice/text routing, local reflexes, steerable multi-step desktop loop, safety guards |
| `src/SherpaAsr.cs`, `src/WhisperServer.cs`, `src/SoundFeed.cs` | Mic capture, Silero VAD, Parakeet/Kroko + local GPU Whisper ASR |
| `src/UiaBridge.cs`, `src/AccessibleTarget.cs`, `src/DexterClient.cs` | Windows UI Automation indexing, native element actions, Dexter-1 pointer worker |
| `src/Live.cs`, `src/FastStatus.cs`, `src/Model.cs`, `src/CodexClient.cs` | Live screen Q&A, OCR fast path, Ollama and optional external planner bridges |
| `src/ScreenConsent.cs`, `src/FeatherWidget.cs`, `src/ListeningBadge.cs` | Screen-recording permission gate, floating orb, fallback badge, response card |
| `src/Memory.cs`, `src/MemorySkill.cs` | Local episodic, semantic, and prospective memory |
| `scripts/` | Model fetch script and headless Dexter-1 worker |
| `ui/` | Feather SVG/PNG/ICO assets and WebView2 overlay |

## License

MIT for Feather's source code, helper scripts, and UI assets — see [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md). Models are downloaded separately under their own licenses.
