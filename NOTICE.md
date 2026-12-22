# Third-party notices

Feather's own source, `scripts/dexter/dexter_host.py`, and UI assets are MIT-licensed (see `LICENSE`). Models are not bundled.

Runtime packages and assets used by the Windows app:

- Microsoft.Web.WebView2 — BSD-style license
- Microsoft.Playwright — Apache-2.0
- NAudio (NAudio.Wasapi, NAudio.WinMM) — MIT
- System.Speech — MIT
- sherpa-onnx and its .NET runtime packages — Apache-2.0
- Feather UI artwork and cursor/icon assets — created for this project

Local models fetched separately (see `scripts/fetch-models.ps1`, never bundled in this repo):

- `qwen3-vl:4b-instruct` (or compatible Ollama VLM) — see upstream model license
- `whisper.cpp` / `ggml-large-v3-turbo-q5_0.bin` (optional) — MIT / Whisper upstream license
- `Earlybird-29M` (optional, MIT) — fine-tuned Moonshine Tiny weights
- `Dexter-1-0.8B-ONNX` (optional) — see upstream model license
- `Swooplet-Omni-2B` GGUF weights (optional) — LFM Open License v1.0 (`SwoopletClient.cs` talks to `llama-server.exe` over HTTP; zero code copied from the PolyForm Noncommercial app repo)
- `echo-vision-1` weights (optional) — research / non-commercial; never bundle publicly
- `sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06` — reported CC-BY-SA by Banafo; check the upstream model card before redistribution or commercial use
- `sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8` / `v3-int8` (optional) — NVIDIA Parakeet is reported CC-BY-4.0

Third-party open-source adaptations (code only):

- `deegolol/echo` (MIT) — cursor physics, loop breaker, pre-warm diff helpers, orb motion, generic UI word guard, in-page tie-break
- `kenveroworks/benson` (MIT) — privacy policy, power policy, browser URL/CDP helpers, streaming scanners, timing/wait policies, Earlybird C# inference port, MCP server skeleton, untrusted payload nonce sanitizer
- `byte271/BlinkDive` (Apache-2.0) — `NativeObservationLane` bounded UIA COM worker lane, `ActionReview` FormKC/CamelCase high-risk label normalization, exterior SoM badge placement for small controls
- `lymvista/DeskDive` (MIT OR Apache-2.0) — `ScoreFocusWindow` tiered ranking & `DWMWA_CLOAKED` filtering, Win11 Notepad 15 ms `VK_PACKET` character gap
- `Rikinshah787/open-skydive` (MIT OR Apache-2.0) — `LessonsStore` per-app repeated-mistake memory, 15 s instant-command repeat window, stuck-turn label-only advisor guidance
- `yiss/parachute` (Apache-2.0) — `AtlasLayout` shelf-packed delta-atlas crops, `ScrollMatch` row-signature vertical scroll verifier, `ScreenInsights` spatial peer/numeric-row/movement notes & `ActionFeedback` nav-vs-write loop guard
