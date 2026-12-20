# Third-party notices

Feather's own source and UI assets are MIT-licensed (see LICENSE). Models are not bundled.

Runtime packages and assets used by the Windows app:

- Microsoft.Web.WebView2 — BSD-style license
- Microsoft.Playwright — Apache-2.0
- NAudio (NAudio.Wasapi, NAudio.WinMM) — MIT
- System.Speech — MIT
- sherpa-onnx and its .NET runtime packages — Apache-2.0
- Feather UI artwork and supplied cursor/icon assets — generated for this project

Local models fetched separately (see `scripts/fetch-models.ps1`):

- `qwen3-vl:2b` / `qwen2.5vl:3b` via Ollama — see their upstream model licenses
- `sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06` — reported CC-BY-SA by Banafo; check the upstream model card before redistribution or commercial use
- `sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8` (optional/experimental) — NVIDIA Parakeet v3 is reported CC-BY-4.0
