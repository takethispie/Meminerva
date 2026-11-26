# Shows the progress of a running `summarize` from its log.
#
#   .\scripts\watch-run.ps1                                  # one snapshot
#   .\scripts\watch-run.ps1 -Follow                          # refresh every 15s (Ctrl+C to stop)
#   .\scripts\watch-run.ps1 -Log "D:\other\run.log"
#
# This exists because the obvious Unix answer (`tail -f`) is not a PowerShell command, and the
# progress line the CLI prints is dense enough to be worth parsing rather than squinting at.

[CmdletBinding()]
param(
    [string]$Log = "",
    [switch]$Follow,
    [int]$EverySeconds = 15
)

# Default to this repository's own GPU run; pass -Log "D:\...\run.log" for another index.
if ([string]::IsNullOrWhiteSpace($Log)) {
    $Log = Join-Path (Split-Path -Parent $PSScriptRoot) ".meminerva-gpu\run.log"
}

function Show-Progress {
    if (-not (Test-Path $Log)) { Write-Host "No log at $Log"; return }
    if ((Get-Item $Log).Length -eq 0) { Write-Host "Log is empty; the run has not printed yet."; return }

    # The per-unit line: [1837/47028 summaries] 43:19 elapsed, ~17:22 left  (generated=1837 failed=40)
    $pattern = '\[(\d+)/(\d+) summaries\]\s*([\d:]+) elapsed.*?generated=(\d+) failed=(\d+)'
    $last = Select-String -Path $Log -Pattern $pattern | Select-Object -Last 1
    if (-not $last) { Write-Host "No progress line yet in $Log"; return }

    $m = $last.Matches[0]
    $done = [int]$m.Groups[1].Value
    $total = [int]$m.Groups[2].Value
    $elapsed = $m.Groups[3].Value
    $generated = [int]$m.Groups[4].Value
    $failed = [int]$m.Groups[5].Value

    $pct = if ($total) { 100.0 * $done / $total } else { 0 }

    # Rate from the run's own elapsed clock, so it needs no assumptions about the machine.
    $parts = $elapsed.Split(':') | ForEach-Object { [int]$_ }
    $seconds = if ($parts.Count -eq 3) { $parts[0]*3600 + $parts[1]*60 + $parts[2] }
               elseif ($parts.Count -eq 2) { $parts[0]*60 + $parts[1] }
               else { [int]$parts[0] }
    $perCall = if ($done) { [math]::Round($seconds / $done, 2) } else { 0 }
    $remaining = $total - $done
    $etaHours = if ($perCall) { [math]::Round($remaining * $perCall / 3600, 1) } else { 0 }

    Write-Host ""
    Write-Host ("  log        {0}" -f $Log)
    Write-Host ("  progress   {0} / {1}  ({2:N1}%)" -f $done, $total, $pct)
    Write-Host ("  rate       {0} s/call" -f $perCall)
    Write-Host ("  ETA        ~{0} h   (elapsed {1})" -f $etaHours, $elapsed)
    if ($failed -gt 0) {
        Write-Host ("  FAILURES   {0}  - check the reasons below" -f $failed) -ForegroundColor Yellow
    } else {
        Write-Host "  failures   0"
    }
    Write-Host ""
}

# Errors are only written to the report at the end of a run, so surface anything the engine logged.
function Show-Failures {
    $errs = Select-String -Path $Log -Pattern "Context size has been exceeded|error:|Exception" |
            Select-Object -Last 3
    if ($errs) {
        Write-Host "  last errors:" -ForegroundColor Yellow
        $errs | ForEach-Object { Write-Host ("    {0}" -f $_.Line.Trim()) }
        Write-Host ""
    }
}

if ($Follow) {
    while ($true) { Clear-Host; Show-Progress; Show-Failures; Start-Sleep -Seconds $EverySeconds }
} else {
    Show-Progress
    Show-Failures
}
