# Feather

A fast, local-first, open-source desktop agent for Windows — an independent alternative to OpenAI Skydive.

Feather is an early alpha built around three goals:

1. **Zero data retention by default.** Screen, microphone, memory and computer-audio context stay on the local machine. There is no telemetry or cloud call in the default path. Memory is stored locally in `%LOCALAPPDATA%\Lightning\memory.json`; computer audio is context-only and never becomes commands; Feather's own speech is excluded; spoken replies are off by default (responses appear on screen).
2. **Faster inference and action.** Deterministic skills run without a model, models are prewarmed, and local OCR/accessibility shortcuts bypass slow vision calls where verified.
3. **Open-source and customizable.** The code is MIT-licensed C#/.NET 9 with a compact, inspectable UI and pluggable local models. Models are not bundled; fetch them locally.

## What is in the alpha

- **Compact Feather orb + listening pill** from the supplied Feather UI, top-center, topmost, click-through outside the orb/pill, draggable with remembered position. Right-click opens the settings panel.
- **Voice-first:** native WASAPI capture → streaming sherpa-onnx recognition with partial hypotheses, fuzzy cleanup for casual speech, wake/politeness handling, interruption ("stop", double-Esc) and correction handling. Text input also works.
- **On-screen responses:** black text on a light, auto-fitting card that shows the whole response without clipping and can be resized ("bigger"/"smaller"), moved ("move it left/right/up/down") and erased. Voice commands can also show text and draw circles/boxes/underlines/arrows/checks/crosses/marker strokes.
- **Human-like memory:** episodic/semantic/prospective memories, associative recall, reinforcement, decay/archiving, corrections, reminders, secret filtering and local persistence.
- **Fast action paths:** open apps/URLs, media/volume/window controls, typing, keys, search, real 2048 play (expectimax solver in an isolated Edge session), verified browser search, accessibility button invocation with visible mouse movement, and OCR fast reads for explicit on-screen status questions.
- **Multi-step agent loop (experimental):** local planner emits one action per step (`OPEN`, `TYPE`, `PRESS`, `CLICK`, `FOCUS`, `SCROLL`, `DRAG`, `WAIT`, `DRAW`, `DONE`, `FAIL`), Feather executes it with real input/UIA, captures a fresh frame and continues. High-risk actions are refused pending approval.
- **Feather cursor:** while Feather is controlling the desktop, the system arrow cursor is replaced with the supplied Feather cursor and restored when idle/stopped.

## Honest status and limits

- Windows 10 19041+ x64 only. Early alpha; not feature-complete and not claiming Skydive parity.
- **Voice:** local sherpa-onnx Kroko model. Measured WER on controlled recordings: clean digital TTS **0.00** (SAPI 0.04); native-WASAPI speaker-to-mic **0.16** (SAPI 1.00); legacy WaveIn **0.28** (SAPI 0.96); silence produced no false commands. Final transcript latency is currently **~1.9–2.0 s** after speech ends (partials change ~1.3 s); faster ASR models are an active investigation.
- **Planner:** uses local `qwen2.5vl:3b` (non-thinking) because `qwen3-vl:2b` spent its token budget on hidden reasoning and returned empty planning content. Vision grounding for arbitrary pixel clicks was measured at **0/8** and is disabled; clicks use Windows UI Automation only.
- **Measured local benchmarks (synthetic/self-owned tests, not matched Skydive runs):** accessibility click p50 **51.6 ms** / p95 **73.9 ms** (130/130 verified); memory recall p50 **2.9 ms** / encode p50 **6.4 ms** including JSON persistence; 2048 warm 20 moves **1.32 s** (first verified action 636 ms); OCR status reads **27.5 ms** median vs 1,136 ms local VLM; warm screen text/status `qwen3-vl:2b` **1.09 s** (16/16).
- Not yet complete: general arbitrary-goal planning, full social posting flows (currently open pages only), matched Skydive/Fefall comparisons, and real-mic validation on every Windows audio device.
- Model licenses: `qwen3-vl:2b`/`qwen2.5vl:3b` via Ollama; Kroko is reported CC-BY-SA by its publisher — check before commercial redistribution.

## Requirements

- Windows 10/11 x64 (build 19041+)
- .NET 9 SDK
- Microsoft Edge WebView2 Runtime
- [Ollama](https://ollama.com) running on `127.0.0.1:11434`
- ~8 GB VRAM recommended (RTX 4060 Laptop 8 GB tested)

## Build and run

```powershell
# 1. Fetch local models (downloads the sherpa ASR model and pulls Ollama models)
powershell -ExecutionPolicy Bypass -File scripts\fetch-models.ps1

# 2. Build
dotnet build Lightning.csproj -c Release

# 3. Run
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe
```

The app starts with the compact Feather orb at the top-center of the primary display and begins listening after the speech model prewarms (~5 s). Right-click the orb for settings; double-Esc or "stop" interrupts.

Run deterministic checks:

```powershell
.\bin\Release\net9.0-windows10.0.19041.0\Feather.exe --self-test
```

## Project layout

- `src/SoundFeed.cs`, `src/SherpaAsr.cs`, `src/Voice.cs` — audio capture, streaming ASR, endpointing, TTS gate
- `src/Brain.cs` — command routing, corrections, fuzzy cleanup, memory/canvas integration, task dispatch
- `src/AgentLoop.cs`, `src/UiaBridge.cs`, `src/AccessibleTarget.cs` — multi-step computer-use loop and Windows accessibility paths
- `src/AnnotationBoard.cs`, `src/CanvasSkill.cs`, `src/Overlay.cs`, `src/FeatherWidget.cs` — on-screen text/drawing and the compact Feather UI host
- `src/Memory.cs`, `src/MemorySkill.cs` — persistent human-like memory
- `src/Model.cs`, `src/FastStatus.cs`, `src/Live.cs` — local Ollama bridge, OCR fast path, live screen context
- `src/BrowserSkills.cs`, `src/TilePlayer.cs` — verified browser search and 2048 play
- `src/FeatherCursor.cs`, `src/Actions.cs` — visible mouse movement and system Feather cursor
- `ui/` — supplied Feather UI assets and styles
- `reference/` — extracted design tokens, motion and mechanics notes

## License

MIT for Feather's source and UI assets. See `LICENSE` and `NOTICE.md` for third-party components and model notices. Models are downloaded separately and are not part of this repository.
