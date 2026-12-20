param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = "Stop"
$models = Join-Path $Root "models"
New-Item -ItemType Directory -Force -Path $models | Out-Null

$kroko = "sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06"
$krokoDir = Join-Path $models $kroko
if (-not (Test-Path (Join-Path $krokoDir "encoder.onnx"))) {
    $url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/$kroko.tar.bz2"
    $tar = Join-Path $models "$kroko.tar.bz2"
    Write-Host "Downloading $kroko ..."
    Invoke-WebRequest -Uri $url -OutFile $tar
    tar -xjf $tar -C $models
    Remove-Item $tar -Force
}

Write-Host "Checking Ollama models ..."
if (-not (Get-Command ollama -ErrorAction SilentlyContinue)) {
    Write-Warning "Ollama is not installed. Install it from https://ollama.com, then run: ollama pull qwen3-vl:4b-instruct"
} else {
    ollama pull qwen3-vl:4b-instruct
}

Write-Host ""
Write-Host "Optional upgrades (not bundled):"
Write-Host "- Local GPU whisper.cpp: place whisper-server.exe under models\whisper-cpp\bin\ and ggml-large-v3-turbo-q5_0.bin under models\whisper-cpp\"
Write-Host "- Parakeet TDT v2/v3 int8: place under models\parakeet\ for fast live partials/fallback"
Write-Host "- Dexter-1 0.8B ONNX: create venv under scripts\dexter\.venv and place model files under scripts\dexter\model\ (worker script: scripts\dexter\dexter_host.py)"
Write-Host "Models ready under $models"
