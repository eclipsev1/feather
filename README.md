# Feather

A fast, local-first, non-hardcoded open-source desktop agent for Windows — an independent alternative to OpenAI Skydive and Freefall.

## Goals

1. **Zero data retention by default.** Screen, microphone, memory, and computer-audio context stay local. No telemetry or cloud call runs in the default path. Cloud ASR (`FEATHER_GROQ=1`) is opt-in only. Spoken TTS replies are permanently disabled — responses render on a compact card directly beneath the top-center orb.
2. **Non-hardcoded general control.** No hardcoded third-party app tables, site URLs, or game routes in `Brain.cs`. Built-in Windows targets plus dynamic `StartApps`, taskbar/desktop UI Automation, and the visual `AgentLoop` handle arbitrary apps and websites.
3. **Faster perception and pointer execution.** Provider-filtered UIA (`click_id` in-memory fast path, 0 px error), local `Qwen3-VL-4B-Instruct` 0-1000 grounding + multi-action batching, optional `Dexter-1 0.8B ONNX` closed-loop pointer worker (`scripts/dexter/dexter_host.py`), WinRT OCR status fast path, and instant keyboard reflexes.

## What is in this release

- **Top-center orb & response card:** compact draggable Feather orb (`SetWindowDisplayAffinity` keeps it invisible to screenshots) with response card directly underneath. Right-click opens settings.
- **100% local GPU ASR:** optional local `whisper.cpp` CUDA `whisper-server.exe` (`ggml-large-v3-turbo-q5_0.bin`, zero rate limits) with `Parakeet` / `Kroko` via `sherpa-onnx` for live partials and fallback. Neutral command vocabulary configurable via `FEATHER_ASR_PROMPT`.
- **Dual-engine clicking & dragging:** Windows UIA `AndCondition` element indexing (`click_id` skips extra VLM calls) + `Qwen3-VL-4B-Instruct` grounding + `Dexter-1` 30 Hz closed-loop motor execution with `UserTookControl` abort (>18 px).
- **Generic OS control & browser reflexes:** dynamic `StartApps` launch, generic process kill/focus, `ctrl+w`/`t`/`r`/`z`/`l`, `alt+left`/`right`, zoom, scroll, and WinRT OCR `FastStatus` reads.
- **Safety guards:** `IsHighRisk`, `AllowsTyping`, `AllowsEnterAfterType`, `AllowsKillApp`, `IsCloseButton`, orb click guard, and `UserTookControl` pointer abort.
- **Human-like memory:** episodic/semantic/prospective memories, associative recall, decay, corrections, reminders, and secret filtering stored locally in `%LOCALAPPDATA%\Lightning\memory.json`.
- **Custom Feather cursor:** replaces the system arrow while Feather controls the desktop and restores it when idle/stopped.
- **No robot voice:** TTS is permanently disabled (`src/Voice.cs`).

## Honest status and limits

- Windows 10/11 x64 (build 19041+) only. Models and Python venvs are downloaded separately and are not bundled.
- **Active loop & steering:** Command (≤8 turns, 45 s), Goal (≤40 turns, 5 min idle-reset, verified finish), and Continuous (no cap until `"stop"` / double-`Esc` / mouse takeover) modes, rolling `note` scratchpad, stuck-strategy pivot, and live mid-run voice steering (`Steer(...)`).
- **Live web/entity discovery:** read-only `src/Knowledge.cs` (`discover` action via DuckDuckGo HTML, zero API keys/cookies, stops cleanly on anti-bot gates) + local `aliases.json` helper.
- **Voice approvals:** `30 s` timeout, stale-HWND auto-cancel Approve/Cancel pause for high-risk clicks.
- `src/BrowserSkills.cs` remains as a reusable Playwright module; hardcoded `2048`/`instagram`/`tweet` voice shortcuts were removed from `Brain.cs`.

## Requirements

- Windows 10/11 x64 (build 19041+)
- .NET 9 SDK
- Microsoft Edge WebView2 Runtime
- [Ollama](https://ollama.com) running on `127.0.0.1:11434`
- ~8 GB VRAM recommended for co-resident `qwen3-vl:4b-instruct` + `Dexter-1 q8` + `whisper.cpp` CUDA

## Environment overrides (all optional)

- `FEATHER_VISION_MODEL` / `FEATHER_PLANNER_MODEL` — override Ollama model names
- `FEATHER_PLANNER_KEY` (or `NVIDIA_API_KEY` / `%LOCALAPPDATA%\Lightning\planner.key` / `nvidia.key`) + `FEATHER_PLANNER_URL` + `FEATHER_PLANNER_API_MODEL` — optional OpenAI-compatible external planner (defaults to NVIDIA NIM `nvidia/nemotron-3.5-super-vl-120b-a12b` when key is set; auto-falls back to local Ollama on `429`/timeout/error)
- `FEATHER_EXTERNAL_LIVE=1` — also route `LiveContext` questions through the external planner slot
- `FEATHER_ASR_PROMPT` — override ASR vocabulary prompt
- `FEATHER_LOCAL_WHISPER=0` — disable local `whisper-server.exe`
- `FEATHER_DEXTER=0` / `FEATHER_DEXTER_VARIANT=q8|fp16` / `FEATHER_DEXTER_SCRIPT` / `FEATHER_DEXTER_PYTHON` / `FEATHER_DEXTER_MODEL`
- `FEATHER_GROQ=1` — opt-in Groq Whisper fallback (requires `GROQ_API_KEY` or `%LOCALAPPDATA%\Lightning\groq.key`)

## Build and run

```powershell
# 1. Fetch base models (see script output for optional Whisper CUDA / Parakeet / Dexter paths)
powershell -ExecutionPolicy Bypass -File scripts\fetch-models.ps1

# 2. Build
dotnet build Lightning.csproj -c Release

# 3. Run deterministic checks
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe --self-test

# 4. Launch Feather
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe
```

## Project layout

- `src/SoundFeed.cs`, `src/SherpaAsr.cs`, `src/WhisperServer.cs`, `src/Voice.cs` — audio capture, local GPU ASR, endpointing, TTS disabled
- `src/Brain.cs` — non-hardcoded routing, reflexes, corrections, memory/canvas integration
- `src/AgentLoop.cs`, `src/Knowledge.cs`, `src/UiaBridge.cs`, `src/AccessibleTarget.cs`, `src/DexterClient.cs` — steerable visual/UIA/Dexter loop and live discovery
- `scripts/dexter/dexter_host.py` — persistent headless Dexter-1 ONNX GPU worker
- `src/AnnotationBoard.cs`, `src/CanvasSkill.cs`, `src/Overlay.cs`, `src/FeatherWidget.cs` — orb, response card, annotations
- `src/Memory.cs`, `src/MemorySkill.cs` — persistent human-like memory
- `src/Model.cs`, `src/FastStatus.cs`, `src/Live.cs` — Ollama bridge, OCR fast path, live screen context
- `src/BrowserSkills.cs`, `src/TilePlayer.cs` — reusable Playwright browser module
- `ui/` — Feather UI assets and styles
- `reference/` — design tokens, motion and mechanics notes

## License

MIT for Feather's source, worker script, and UI assets. See `LICENSE` and `NOTICE.md` for third-party notices. Models are downloaded separately.
