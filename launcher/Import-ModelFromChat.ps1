$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)

function Send-ImportEvent {
    param([object]$Event)
    [Console]::Out.WriteLine(($Event | ConvertTo-Json -Compress -Depth 4))
    [Console]::Out.Flush()
}

$cancelPath = $env:LOCALAI_CHAT_IMPORT_CANCEL
$script:cancelled = $false
$lock = $null
$locked = $false
try {
    $source = $env:LOCALAI_CHAT_IMPORT_SOURCE
    if ([string]::IsNullOrWhiteSpace($source) -or [string]::IsNullOrWhiteSpace($cancelPath)) {
        throw 'Choose a model file in Local AI Chat.'
    }
    . (Join-Path $PSScriptRoot 'ModelLibrary.ps1')
    $lockId = Get-LocalAIProfileId -Value $PSScriptRoot.TrimEnd('\').ToLowerInvariant()
    $lock = New-Object Threading.Mutex($false, ('Local\LocalAI.ChatImport.' + $lockId))
    try { $locked = $lock.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw 'Another import is running for this installation.' }

    $callback = {
        param($update)
        if ($update.Percent -lt 100 -and [IO.File]::Exists($cancelPath)) {
            $script:cancelled = $true
            throw 'Import cancelled. Your original file was kept.'
        }
        if ($update.Percent -lt 100) {
            Send-ImportEvent @{ Type='progress'; Percent=$update.Percent; Message=$update.Message }
        }
    }
    $model = Import-LocalAIModel -Root $PSScriptRoot -Path $source -ProgressCallback $callback
    Send-ImportEvent @{
        Type='complete'; ProfilePath=$model.ProfilePath; ModelPath=$model.ModelPath
        DisplayName=$model.DisplayName; AlreadyImported=$model.AlreadyImported
    }
} catch {
    $type = if ($script:cancelled) { 'cancelled' } else { 'error' }
    Send-ImportEvent @{ Type=$type; Message=$_.Exception.Message }
    exit 1
} finally {
    if ($locked) { $lock.ReleaseMutex() }
    if ($lock) { $lock.Dispose() }
}
