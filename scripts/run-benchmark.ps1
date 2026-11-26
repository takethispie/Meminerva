# Runs the Meminerva benchmark against a real endpoint.
#
# The API key is read with hidden input (or taken from the environment if already set) and exported
# to the child process, so it never reaches the command line, the shell history, or any agent. The
# benchmark itself only ever sees it as an environment variable.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\run-benchmark.ps1
#   .\scripts\run-benchmark.cmd            # same thing, double-clickable
#
# Read the results as: same model, same instructions, same context budget, one answer call each.

[CmdletBinding()]
param(
    [string]$Index = ".meminerva-llm",
    [string]$Repo = ".",
    [string]$BaseUrl = "https://openrouter.ai/api/v1",
    [string]$ChatModel = "openai/gpt-4o-mini",
    [string]$EmbedModel = "openai/text-embedding-3-small",
    [int]$PerFamily = 12,
    [int]$ContextBudget = 4000,
    [string]$Out = "benchmark-results.json",
    [switch]$ContextOnly
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

if (-not $env:MEMINERVA_API_KEY) {
    $secure = Read-Host "API key (input hidden, never written to disk)" -AsSecureString
    $env:MEMINERVA_API_KEY = [Runtime.InteropServices.Marshal]::PtrToStringAuto(
        [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure))
}
if (-not $env:MEMINERVA_API_KEY) { Write-Error "No key supplied."; exit 2 }

$env:MEMINERVA_BASE_URL = $BaseUrl
$env:MEMINERVA_CHAT_MODEL = $ChatModel
$env:MEMINERVA_EMBED_MODEL = $EmbedModel

Write-Host "Benchmarking against $BaseUrl ($ChatModel)"
Write-Host "  index          $Index"
Write-Host "  repo (baseline reads these sources) $Repo"
Write-Host "  per family     $PerFamily"
Write-Host "  context budget $ContextBudget tokens per strategy"
Write-Host ""

$args = @(
    "run", "--project", "benchmarks/Meminerva.Benchmark", "--",
    "--index", $Index, "--repo", $Repo,
    "--per-family", "$PerFamily", "--context-budget", "$ContextBudget",
    "--out", $Out
)
if ($ContextOnly) { $args += "--context-only" }

dotnet @args
exit $LASTEXITCODE
