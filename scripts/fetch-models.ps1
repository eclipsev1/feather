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
    Write-Warning "Ollama is not installed. Install it from https://ollama.com, then run: ollama pull qwen3-vl:2b; ollama pull qwen2.5vl:3b"
} else {
    ollama pull qwen3-vl:2b
    ollama pull qwen2.5vl:3b
}
Write-Host "Models ready under $models"
