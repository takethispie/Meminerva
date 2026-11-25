#Requires -Version 5.1
<#
Live OpenRouter check for Meminerva - PowerShell version.

Why this exists: the .sh version needs a working bash, and on Windows 'bash' is often the
WSL launcher (C:\Windows\System32\bash.exe), which fails with no WSL distro. PowerShell is
always present, so this variant sidesteps the whole problem.

Your API key never passes through the agent: this script prompts locally with hidden input
(no shell history, no command line, no conversation) and sends it only to openrouter.ai.
Nothing prints the key.

  powershell -ExecutionPolicy Bypass -File scripts\live-openrouter-check.ps1
  powershell -ExecutionPolicy Bypass -File scripts\live-openrouter-check.ps1 -Full
  powershell -ExecutionPolicy Bypass -File scripts\live-openrouter-check.ps1 -KeyFile C:\path\key.txt

Or just double-click scripts\live-openrouter-check.ps1 (it holds the window open at the end).

Env overrides: MEMINERVA_BASE_URL, MEMINERVA_CHAT_MODEL, MEMINERVA_EMBED_MODEL,
               MEMINERVA_HTTP_REFERER, MEMINERVA_APP_TITLE, MEMINERVA_API_KEY
#>
[CmdletBinding()]
param(
    [switch]$Full,
    [string]$KeyFile,
    [string]$BaseUrl = $(if ($env:MEMINERVA_BASE_URL) { $env:MEMINERVA_BASE_URL } else { 'https://openrouter.ai/api/v1' }),
    [string]$ChatModel = $(if ($env:MEMINERVA_CHAT_MODEL) { $env:MEMINERVA_CHAT_MODEL } else { 'openai/gpt-4o-mini' }),
    [string]$EmbedModel = $(if ($env:MEMINERVA_EMBED_MODEL) { $env:MEMINERVA_EMBED_MODEL } else { 'openai/text-embedding-3-small' })
)

$ErrorActionPreference = 'Stop'

function Get-ApiKey {
    if ($env:MEMINERVA_API_KEY) { return $env:MEMINERVA_API_KEY.Trim() }
    if ($KeyFile) {
        if (-not (Test-Path -LiteralPath $KeyFile)) { throw "key file not found: $KeyFile" }
        return (Get-Content -Raw -LiteralPath $KeyFile).Trim()
    }
    $secure = Read-Host -Prompt 'OpenRouter API key (input hidden)' -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

# Invoke-Api <path> [body] -> @{ Status = int; Content = string }; never throws on HTTP errors.
function Invoke-Api {
    param([string]$Path, [string]$Body, [string]$Method = 'Post')
    try {
        $params = @{
            Uri             = "$BaseUrl/$Path"
            Method          = $Method
            Headers         = $script:Headers
            UseBasicParsing = $true
        }
        if ($Body) {
            $params['ContentType'] = 'application/json'
            $params['Body'] = $Body
        }
        $resp = Invoke-WebRequest @params
        return @{ Status = [int]$resp.StatusCode; Content = [string]$resp.Content }
    }
    catch {
        $status = 0
        $content = $_.Exception.Message
        $response = $_.Exception.Response
        if ($response) {
            try { $status = [int]$response.StatusCode } catch { }
            try {
                $stream = $response.GetResponseStream()
                if ($stream) {
                    $reader = New-Object IO.StreamReader($stream)
                    $content = $reader.ReadToEnd()
                }
            } catch { }
        }
        return @{ Status = $status; Content = $content }
    }
}

$key = Get-ApiKey
if (-not $key) {
    Write-Host 'No API key supplied (pass -KeyFile, set MEMINERVA_API_KEY, or run interactively).' -ForegroundColor Red
    exit 2
}

# The CLI runs as a child process and reads MEMINERVA_API_KEY from the environment, so it
# must be set in $env: - without this, --llm silently falls back to deterministic summaries.
$env:MEMINERVA_API_KEY = $key

$script:Headers = @{
    Authorization        = "Bearer $key"
    'HTTP-Referer'       = $(if ($env:MEMINERVA_HTTP_REFERER) { $env:MEMINERVA_HTTP_REFERER } else { 'https://localhost/meminerva' })
    'X-OpenRouter-Title' = $(if ($env:MEMINERVA_APP_TITLE) { $env:MEMINERVA_APP_TITLE } else { 'Meminerva' })
}

$fail = 0

Write-Host '== 1/3 reachability =='
Write-Host "   base: $BaseUrl"
$models = Invoke-Api -Path 'models' -Method Get
Write-Host "   GET /models -> HTTP $($models.Status)"
if ($models.Status -ne 200) { Write-Host '   !! cannot reach the API (check the base URL / network)' -ForegroundColor Red; $fail = 1 }

Write-Host ''
Write-Host "== 2/3 chat: $ChatModel =="
$chat = Invoke-Api -Path 'chat/completions' -Body (@{
    model      = $ChatModel
    messages   = @(@{ role = 'user'; content = 'Reply with the single word: ok' })
    max_tokens = 5
} | ConvertTo-Json -Depth 6 -Compress)
Write-Host "   POST /chat/completions -> HTTP $($chat.Status)"
if ($chat.Status -eq 200 -and $chat.Content -match '"choices"') {
    Write-Host '   choices[0].message.content present: yes'
    try {
        $reply = ($chat.Content | ConvertFrom-Json).choices[0].message.content
        Write-Host "   reply: $reply"
    } catch { }
}
elseif ($chat.Status -eq 200) {
    Write-Host "   !! response has no 'choices' - our parser would return empty text" -ForegroundColor Red
    Write-Host "   $($chat.Content)"
    $fail = 1
}
else {
    Write-Host "   $($chat.Content)" -ForegroundColor Red
    $fail = 1
}

Write-Host ''
Write-Host "== 3/3 embeddings: $EmbedModel =="
$embed = Invoke-Api -Path 'embeddings' -Body (@{
    model           = $EmbedModel
    input           = @('hello from meminerva')
    encoding_format = 'float'
} | ConvertTo-Json -Depth 6 -Compress)
Write-Host "   POST /embeddings -> HTTP $($embed.Status)"
if ($embed.Status -eq 200 -and $embed.Content -match '"embedding"') {
    $dims = 0
    try { $dims = ($embed.Content | ConvertFrom-Json).data[0].embedding.Count } catch { }
    Write-Host "   data[0].embedding present: yes ($dims dimensions returned)"
}
elseif ($embed.Status -eq 200) {
    Write-Host "   !! response has no 'embedding' - vector parsing would break" -ForegroundColor Red
    Write-Host "   $($embed.Content)"
    $fail = 1
}
else {
    Write-Host "   $($embed.Content)" -ForegroundColor Red
    $fail = 1
}

Write-Host ''
if ($fail -ne 0) {
    Write-Host 'RESULT: one or more live checks FAILED (see above).' -ForegroundColor Red
    exit 1
}
Write-Host 'RESULT: OpenRouter reachable; chat + embeddings match the shapes Meminerva parses.' -ForegroundColor Green

if ($Full) {
    Write-Host ''
    Write-Host '== 4/4 end-to-end CLI (this makes many model calls and COSTS MONEY) =='
    $env:MEMINERVA_BASE_URL = $BaseUrl
    $env:MEMINERVA_CHAT_MODEL = $ChatModel
    $env:MEMINERVA_EMBED_MODEL = $EmbedModel
    $repoRoot = Split-Path -Parent $PSScriptRoot
    Push-Location $repoRoot
    try {
        dotnet run --project src/Meminerva.Cli -- index src/Meminerva.Storage --out .meminerva-live
        dotnet run --project src/Meminerva.Cli -- summarize --llm --force --out .meminerva-live
        Write-Host ''
        Write-Host '   inspect the real (LLM-written) summaries:'
        dotnet run --project src/Meminerva.Cli -- query 'how does the vector store search work' --out .meminerva-live
    }
    finally { Pop-Location }
}
