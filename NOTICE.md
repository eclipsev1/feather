# Third-party notices

Feather's own source, `scripts/dexter/dexter_host.py`, and UI assets are MIT-licensed (see `LICENSE`). Models are not bundled.

Runtime packages and assets used by the Windows app:

- Microsoft.Web.WebView2 — BSD-style license
- Microsoft.Playwright — Apache-2.0
- NAudio (NAudio.Wasapi, NAudio.WinMM) — MIT
- System.Speech — MIT
- sherpa-onnx and its .NET runtime packages — Apache-2.0
- Feather UI artwork and cursor/icon assets — created for this project

Local models fetched separately (see `scripts/fetch-models.ps1`):

- `qwen3-vl:4b-instruct` (or compatible Ollama VLM) — see upstream model license
- `whisper.cpp` / `ggml-large-v3-turbo-q5_0.bin` (optional) — MIT / Whisper upstream license
- `Dexter-1-0.8B-ONNX` (optional) — see upstream model license
- `sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06` — reported CC-BY-SA by Banafo; check the upstream model card before redistribution or commercial use
- `sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8` / `v3-int8` (optional) — NVIDIA Parakeet is reported CC-BY-4.0
