<#
Configure the current PowerShell session for `summarize --llm` against OpenRouter.

DOT-SOURCE it, so the environment variables land in YOUR session. Running it normally would
set them in a child process, and they would disappear when it exited:

    . .\scripts\use-openrouter.ps1

The key is never echoed and never written to disk. Skip the prompt by passing -ApiKey, or by
having MEMINERVA_API_KEY already set (so re-running is idempotent).
#>
[CmdletBinding()]
param(
    [string]$ApiKey,
    [string]$BaseUrl  = 'https://openrouter.ai/api/v1',
    [string]$ChatModel = 'openai/gpt-4o-mini',
    [string]$EmbedModel = 'openai/text-embedding-3-small'
)

if (-not $ApiKey) { $ApiKey = $env:MEMINERVA_API_KEY }

if (-not $ApiKey) {
    $secure = Read-Host -Prompt 'OpenRouter API key (input hidden)' -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { $ApiKey = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

if (-not $ApiKey) {
    Write-Host 'No key supplied - nothing was set.' -ForegroundColor Red
    return
}

$env:MEMINERVA_API_KEY     = $ApiKey
$env:MEMINERVA_BASE_URL    = $BaseUrl
$env:MEMINERVA_CHAT_MODEL  = $ChatModel
$env:MEMINERVA_EMBED_MODEL = $EmbedModel

Write-Host ("Set for this session: {0}  chat={1}  embeddings={2}" -f $BaseUrl, $ChatModel, $EmbedModel) -ForegroundColor Green
Write-Host 'Next:  dotnet run --project src/Meminerva.Cli -- provider'
