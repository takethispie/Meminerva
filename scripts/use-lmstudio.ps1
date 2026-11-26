# Points Meminerva at LM Studio (local, GPU) for chat and keeps embeddings on Ollama.
#
#   . .\scripts\use-lmstudio.ps1          # note the leading dot: the variables must land in YOUR scope
#
# Why split: LM Studio serves the model from VRAM (~1.5s per summary call on an RX 9070 XT, vs 11.6s
# on CPU), while embeddings stay on the already-running Ollama - they are cheap and would otherwise
# compete for VRAM. MEMINERVA_EMBED_BASE_URL is what makes that possible.

[CmdletBinding()]
param(
    [string]$Model = "deepseek-coder-v2-lite-instruct",
    [string]$EmbedBaseUrl = "http://127.0.0.1:11434/v1",
    [string]$EmbedModel = "nomic-embed-text:latest",
    [int]$EmbedDims = 768,
    [int]$ContextLength = 8192
)

$ErrorActionPreference = "Stop"
$lms = "$env:USERPROFILE\.lmstudio\bin\lms.exe"
if (-not (Test-Path $lms)) { Write-Error "lms.exe not found at $lms - install LM Studio first."; return }

# The runtime must be the Vulkan one for AMD cards: check with `lms runtime ls`.
& $lms server start | Out-Null
& $lms load $Model --gpu max --context-length $ContextLength -y | Select-Object -Last 3

$env:MEMINERVA_BASE_URL    = "http://127.0.0.1:1234/v1"
$env:MEMINERVA_CHAT_MODEL  = $Model
$env:MEMINERVA_ALLOW_NO_KEY = "1"          # LM Studio needs no key
$env:MEMINERVA_EMBED_BASE_URL = $EmbedBaseUrl
$env:MEMINERVA_EMBED_MODEL = $EmbedModel
$env:MEMINERVA_EMBED_DIMS  = "$EmbedDims"
Remove-Item Env:MEMINERVA_API_KEY -ErrorAction SilentlyContinue
Remove-Item Env:MEMINERVA_EMBED_API_KEY -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "Meminerva -> LM Studio ($Model, GPU) with embeddings on $EmbedBaseUrl"
Write-Host "Verify with:  dotnet run --project src/Meminerva.Cli -- provider"
Write-Host "Cost a run:   dotnet run --project src/Meminerva.Cli -- estimate --out <index>"
Write-Host "Free the GPU: & '$lms' unload --all"
