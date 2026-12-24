<p align="center">
  <img src="ui/assets/App.png" width="96" height="96" alt="Feather logo" />
</p>

<h1 align="center">Feather</h1>

<p align="center">
  <strong>Low-latency, local-first Windows desktop agent controlled by voice or text.</strong><br />
  Live DXGI motion awareness, Windows UI Automation, local GPU vision &amp; speech, and optional OpenAI-compatible fast planning.
</p>

> **Early Beta:** Active engineering build. Expect rough edges and keep `Esc` twice handy to halt immediately.

<p align="center">
  <img src="https://img.shields.io/badge/Windows-10%2F11%20x64-0078D6?style=flat-square&logo=windows" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square&logo=dotnet" alt=".NET 9" />
  <img src="https://img.shields.io/badge/GPU-CUDA%2012%20(8%20GB%20VRAM)-76B900?style=flat-square&logo=nvidia" alt="CUDA 12" />
  <img src="https://img.shields.io/badge/License-MIT-blue?style=flat-square" alt="MIT License" />
</p>

## What Feather does

Feather runs as a compact floating orb at the top of your screen (`SetWindowDisplayAffinity` excluded from captures unless configured otherwise). It combines:

- **Local voice pipeline:** `Silero VAD` + `SmartTurn v3.2` + `Parakeet TDT 0.6B int8` + local GPU `whisper-server.exe` (`large-v3-turbo-q5_0` CUDA0, `-mc 0`), with echo filtering, speculative onset JPEG capture, and phonetic/stutter cleanup.
- **Live desktop perception (no extra cloud vision models):**
  - `6.6 fps` DXGI motion ring (`ScreenHistory.cs`, `MaxFrames=18`, `MaxTotalBytes=1.5 MB`)
  - Full-resolution `1280px` prefix-cached `NOW` frame (`detail: high`, pre-encoded on speech onset)
  - Timestamped cyan motion-box filmstrip (`detail: low`, 6 tiles for explicit history/status questions, 3 tiles on passive recent motion `< 4 s`)
  - `30 s` append-only `VisualEventLog` tail + optional `45 s` PC audio context
- **Fast local OS & browser actions:** direct window switching, Start-menu/app launch, active-browser single-instance IPC URL open (`Actions.cs`, zero typing), clipboard-preserving instant URL paste for address bars, fractional `83 Hz` `WM_MOUSEWHEEL` smooth auto-scrolling (`PostMessageW`, yields on `Ctrl`/`Shift`), bounded Windows UI Automation (`UiaBridge.cs`), multi-tab close with tie handling, and OCR click verification + automatic escalation to `AgentLoop`.
- **Safety & privacy:** non-bypassable money/booking confirmation (`UiaBridge.IsMoneyOrBooking`, including multi-language payment verbs), fail-closed sensitive-window guards (`PrivacyAppPolicy`, `PrivacyRedactor`, `VisualPrivacyMasker`), unrequested close/bookmark/ocean-pin guards, and real OS cursor kept visible by default.
- **Optional local GPU VLM / grounding:** `Swooplet-Omni-2B` (`Q8_0`, `llama-server.exe` CUDA0 on port `8091`) for local grounding, close-up crop refinement, and fast routing.
- **Optional local 1-token UIA router (compiled, opt-in):** `UiaRouterClient.cs` (`FEATHER_UIA_ROUTER=1`, port `8092`) implementing a linearized-UIA `Route -> Decide -> Verify` cascade over a local GGUF model + LoRA adapter.
- **Optional cloud planner:** OpenAI-compatible fast planner (e.g. Fireworks DeepSeek `ultrafast`) with prefix caching.

## Requirements

- **Windows 10/11 x64** (build `19041+`)
- **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)** & **Edge WebView2 Runtime**
- **NVIDIA GPU** (tuned for `8 GB` VRAM laptop GPUs: `~3.8 GB` with Feather + `Swooplet-Omni-2B` + `whisper-server`, `~5.1 GB` adding a `1.7B` `Q4_K_M` UIA router)
- **Models under `models\`** (not committed): `llama-cpp\llama-server.exe`, `swooplet-omni-2b\`, `whisper-cpp\`, `parakeet\`, `audio\`, and optional `uia-router\`

## Build, test, and run (PowerShell 5.1)

```powershell
# Build Release
dotnet build Lightning.csproj -c Release -o bin\Release\net9.0-windows10.0.19041.0 --nologo

# Run offline self-tests (CommandChecks, MemoryChecks, SoundMatch, UIA/safety guards)
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe --self-test

# Launch Feather
Start-Process .\bin\Release\net9.0-windows10.0.19041.0\Feather.exe

# Reset screen-recording consent prompt
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe --reset-screen-consent
```

## Controls & safety

| Action | How |
| --- | --- |
| Stop immediately | Press **`Esc` twice** |
| Take back control mid-task | Move mouse or press a key |
| Type a command | Click the orb |
| Menu / settings / telemetry | Right-click the orb |
| Approve / deny risky click | Click card, say `"confirm"` / `"cancel"`, or wait 30 s auto-cancel |

## Key environment variables

Local config lives in `%LOCALAPPDATA%\Lightning\config.json` (logs: `lightning.log`, memory: `memory.json`). Environment overrides:

| Variable | Purpose |
| --- | --- |
| `FEATHER_SWOOPLET=1` / `FEATHER_SWOOPLET_WARM=1` / `FEATHER_SWOOPLET_ROUTE=1` | Enable local `Swooplet-Omni-2B` (`llama-server` port `8091`) |
| `FEATHER_UIA_ROUTER=1` / `FEATHER_UIA_ROUTER_PORT=8092` | Enable opt-in 1-token UIA router (`models\uia-router\`) |
| `FEATHER_LOCAL_WHISPER=0` | Disable local `whisper-server.exe` GPU backend |
| `FEATHER_SILERO_VAD=0` | Disable Silero VAD |
| `FEATHER_QWEN3_ASR=1` | Opt-in Qwen3-ASR tie-breaker on substantive Whisper/Parakeet disagreement |
| `FEATHER_HIDE_OS_CURSOR=1` | Opt-in blanking of OS cursors while Feather's companion arrow is visible |
| `FEATHER_PLANNER_KEY` / `FEATHER_PLANNER_URL` / `FEATHER_PLANNER_API_MODEL` | OpenAI-compatible planner override |
| `FEATHER_EXTERNAL_LIVE=1` / `FEATHER_EXTERNAL_CONTINUOUS=1` | Allow live Q&A / continuous loops to use configured planner |
| `FEATHER_LLAMA_SERVER` | Override path to `llama-server.exe` |

## Project layout

| Path | Responsibility |
| --- | --- |
| `src/Actions.cs` | Window/input primitives, active-browser IPC URL open, URL paste, fractional `WM_MOUSEWHEEL` |
| `src/Brain.cs` | Fast command routing, OCR `DoClick` + bottom-bar guard, `close-all-tabs`, `AgentLoop` escalation |
| `src/AgentLoop.cs` | Steerable multi-step loop, smooth auto-scroll, round reset, water/money/chrome guards |
| `src/Live.cs` | Live screen Q&A, onset JPEG reuse, 3/6-tile filmstrip gate, `LiveTelemetrySummary` |
| `src/ScreenHistory.cs`, `src/VisualEventLog.cs`, `src/DxgiCapture.cs` | `6.6 fps` DXGI ring, cyan motion-box filmstrip, 30 s event tail |
| `src/SpeculativeCache.cs` | Speech-onset pre-captured & masked `1280px q80` JPEG + UIA snapshot |
| `src/UiaBridge.cs`, `src/TargetResolver.cs`, `src/OcrSnapper.cs` | Bounded UIA lane, tie-aware tab closing, `IsMoneyOrBooking`, click proof |
| `src/SwoopletClient.cs`, `src/UiaRouterClient.cs` | Local `llama-server.exe` CUDA clients (`8091` vision/route, `8092` 1-token router) |
| `src/SherpaAsr.cs`, `src/WhisperServer.cs`, `src/SmartTurnGate.cs`, `src/FuzzyCommands.cs` | Mic capture, VAD, SmartTurn, Parakeet + Whisper, phonetic/stutter cleanup |
| `src/FeatherWidget.cs`, `src/Launcher.cs`, `src/StreamerModeServer.cs` | Orb UI, menu/telemetry panel, local preview server (`17845`) |
| `src/Memory.cs`, `src/MemorySkill.cs`, `src/LessonsStore.cs`, `src/MacroStore.cs` | Local persistent memory, lessons, macros |
| `src/CommandChecks.cs`, `src/MemoryChecks.cs` | Offline `--self-test` verification suite |

## License

MIT for Feather source code and UI assets — see [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md). Downloaded model weights keep their respective licenses.
