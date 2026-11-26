# Runs the full summarisation of an already-indexed repository on a local GPU, then closes the gaps.
#
#   .\scripts\run-gpu.ps1                                       # this repo's own index (.meminerva-gpu)
#   .\scripts\run-gpu.ps1 -Index "G:\dev\meminerva-genelife"    # any other index
#   .\scripts\run-gpu.ps1 -Index <dir> -SkipGapPass             # bulk pass only
#
# Index first if the directory has no graph.json yet:
#   meminerva index <solution.sln> --out .meminerva-gpu
#
# Why two passes: the engine divides its unified KV cache between the requests that are in flight,
# so a narrow context is fast but rejects the longest prompts (the densely-connected symbols whose
# neighbourhood block is huge - about 5% of them). A wide context accepts everything and costs
# roughly 4.5x the throughput. Neither is right for the whole run, so: run the bulk narrow, then
# re-run wide, which only revisits what the first pass could not do. `summarize` skips symbols that
# already have a summary, so the second pass costs only the gaps.
#
# Safe to re-run: progress lives in graph.json inside the index, checkpointed every 25 symbols.
# A pass never overwrites work it cannot reproduce - the CLI refuses to replace non-free summaries
# without an explicit --force, which this script deliberately never passes.

[CmdletBinding()]
param(
    [string]$Index        = "",
    [int]   $BulkContext  = 8192,
    [int]   $GapContext   = 32768,
    [int]   $Parallel     = 4,
    [string]$Model        = "deepseek-coder-v2-lite-instruct",
    [int]   $Limit        = 0,          # 0 = everything; a small value is a cheap smoke test
    [switch]$SkipGapPass
)

# Deliberately not "Stop": PowerShell 7 can turn a non-zero exit from a native command (lms, dotnet)
# into a terminating error, and `lms unload --all` exits non-zero when there is nothing loaded.
# The prerequisites below are checked explicitly instead.
$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

# Default to this repository's own GPU index. Resolved here rather than in the parameter default, so
# that a relative path is not resolved against whatever directory the caller happened to be in.
if ([string]::IsNullOrWhiteSpace($Index)) { $Index = Join-Path $repo ".meminerva-gpu" }

$lms = Join-Path $env:USERPROFILE ".lmstudio\bin\lms.exe"
$cli = Join-Path $repo "src\Meminerva.Cli\bin\Debug\net10.0\Meminerva.Cli.dll"
$log = Join-Path $Index "run.log"

# The CLI is a native program: it is not path-translated, so the index must be given as a native
# path (G:/...) and never an MSYS one (/g/...).
$nativeIndex = $Index -replace '\\', '/'

foreach ($d in @($Index)) {
    if (-not (Test-Path $d)) { throw "No index directory at $d" }
}
if (-not (Test-Path $cli)) { throw "CLI not built: $cli" }
if (-not (Test-Path $lms)) { throw "lms.exe not found: $lms" }

# Chat on the GPU; embeddings stay on the CPU endpoint so they do not compete for VRAM.
$env:MEMINERVA_BASE_URL       = "http://127.0.0.1:1234/v1"
$env:MEMINERVA_ALLOW_NO_KEY   = "1"
$env:MEMINERVA_CHAT_MODEL     = $Model
$env:MEMINERVA_EMBED_BASE_URL = "http://127.0.0.1:11434/v1"
$env:MEMINERVA_EMBED_MODEL    = "nomic-embed-text:latest"
$env:MEMINERVA_EMBED_DIMS     = "768"

function Load-Model([int]$Context, [int]$Slots, [string]$Why) {
    Write-Host ""
    Write-Host ("=== loading {0}: context {1} x {2} slots ({3}) ===" -f $Model, $Context, $Slots, $Why)
    & $lms unload --all 2>&1 | Out-Null
    & $lms load $Model --gpu max --context-length $Context --parallel $Slots -y 2>&1 |
        Select-Object -Last 2 | ForEach-Object { Write-Host "    $_" }
}

function Run-Pass([string]$Name) {
    Write-Host ""
    Write-Host ("=== {0} ===" -f $Name)
    $cliArgs = @($cli, "summarize", "--llm", "--concurrency", "$Parallel", "--out", $nativeIndex)
    if ($Limit -gt 0) { $cliArgs += @("--limit", "$Limit") }
    # Not Tee-Object: on Windows PowerShell 5.1 it writes UTF-16, which turns the log into a "binary
    # file" for grep and hides the newest lines from Select-String. Add-Content -Encoding utf8 appends
    # UTF-8 on both 5.1 and 7.
    & dotnet @cliArgs 2>&1 | ForEach-Object {
        $line = $_.ToString()
        Write-Host $line
        Add-Content -Path $log -Value $line -Encoding utf8
    }
}

Load-Model $BulkContext $Parallel "bulk pass"
Run-Pass "bulk pass: every symbol it can fit"

if (-not $SkipGapPass) {
    Load-Model $GapContext $Parallel "gap pass"
    Run-Pass "gap pass: only what the narrow context rejected"
}

Write-Host ""
Write-Host "=== done ==="
Write-Host "  index : $Index"
Write-Host "  log   : $log"
Write-Host "  with the GPU free again:  & `"$lms`" unload --all"
