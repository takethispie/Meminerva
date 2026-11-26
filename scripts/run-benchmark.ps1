# Runs the Meminerva benchmark against a real endpoint.
#
# The API key is read with hidden input (or taken from the environment if already set) and exported
# to the child process, so it never reaches the command line, the shell history, or any agent. The
# benchmark itself only ever sees it as an environment variable.
#
# A local endpoint needs no key at all: pass -AllowNoKey (or set MEMINERVA_ALLOW_NO_KEY=1) and point
# -BaseUrl at it, e.g.
#   powershell -File scripts\run-benchmark.ps1 -BaseUrl http://127.0.0.1:1234/v1 \
#       -ChatModel deepseek-coder-v2-lite-instruct -AllowNoKey
# With standard input redirected the script refuses to prompt rather than waiting forever.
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
    [string]$EmbedBaseUrl = "",
    [switch]$AllowNoKey,
    [switch]$ContextOnly
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

# A local endpoint (LM Studio, Ollama, vLLM) needs no key, so there has to be a path that does not
# demand one: otherwise a headless run can only block on the prompt below.
$keyless = $AllowNoKey -or $env:MEMINERVA_ALLOW_NO_KEY -eq '1'
if (-not $env:MEMINERVA_API_KEY -and $keyless) {
    $env:MEMINERVA_ALLOW_NO_KEY = '1'
    Write-Host "No API key supplied: running keyless against $BaseUrl (MEMINERVA_ALLOW_NO_KEY=1)."
}
elseif (-not $env:MEMINERVA_API_KEY) {
    # Never wait on a prompt nobody can answer. With input redirected - a wrapper, a CI job, an agent
    # driving the script - Read-Host blocks indefinitely and the run looks like it is merely slow.
    if ([Console]::IsInputRedirected) {
        Write-Error ("No API key and standard input is redirected, so it cannot prompt. Set " +
            "MEMINERVA_API_KEY, or pass -AllowNoKey for a local endpoint " +
            "(e.g. -BaseUrl http://127.0.0.1:1234/v1 -ChatModel deepseek-coder-v2-lite-instruct).")
        exit 2
    }
    $secure = Read-Host "API key (input hidden, never written to disk)" -AsSecureString
    $env:MEMINERVA_API_KEY = [Runtime.InteropServices.Marshal]::PtrToStringAuto(
        [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure))
}
if (-not $env:MEMINERVA_API_KEY -and -not $env:MEMINERVA_ALLOW_NO_KEY) { Write-Error "No key supplied."; exit 2 }

$env:MEMINERVA_BASE_URL = $BaseUrl
$env:MEMINERVA_CHAT_MODEL = $ChatModel
$env:MEMINERVA_EMBED_MODEL = $EmbedModel
# Optional: keep embeddings on a different endpoint than chat (a local Ollama, say) so a benchmark
# against a remote chat model still compares like for like on retrieval.
if ($EmbedBaseUrl) { $env:MEMINERVA_EMBED_BASE_URL = $EmbedBaseUrl }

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
