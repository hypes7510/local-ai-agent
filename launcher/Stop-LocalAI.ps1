param([switch]$RequireIdle, [switch]$NoDialogs)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

try {
    $config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'config.json') -Raw | ConvertFrom-Json
    $serverPath = [IO.Path]::GetFullPath([string]$config.serverPath)
    $statePath = Join-Path $PSScriptRoot 'run\server.json'
    if (-not (Test-Path -LiteralPath $statePath)) {
        Write-Host 'Local AI is already stopped.'
        exit 0
    }
    $saved = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    $managedProcess = Get-Process -Id ([int]$saved.pid) -ErrorAction SilentlyContinue
    if ($null -eq $managedProcess) {
        Remove-Item -LiteralPath $statePath -Force
        Write-Host 'Local AI is already stopped.'
        exit 0
    }
    if ($managedProcess.Path -ine $serverPath -or
        $managedProcess.StartTime.ToUniversalTime().ToString('o') -ne $saved.startTimeUtc) {
        Remove-Item -LiteralPath $statePath -Force
        throw 'The saved process no longer belongs to this Local AI session. No process was stopped.'
    }
    if ($RequireIdle) {
        $port = [int]$config.port
        if ($port -lt 1 -or $port -gt 65535 -or
            -not @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction Stop |
                Where-Object OwningProcess -eq $managedProcess.Id).Count) { throw 'Cannot verify the local server is idle.' }
        $slots = @(Invoke-RestMethod -Uri ("http://127.0.0.1:$port/slots") -TimeoutSec 3)
        if (-not $slots.Count -or @($slots | Where-Object {$_.is_processing -ne $false}).Count) {
            throw 'The local model is busy.'
        }
    }
    Stop-Process -InputObject $managedProcess -Force
    Remove-Item -LiteralPath $statePath -Force
    Write-Host 'Local AI stopped. Its RAM and GPU memory are now available again.'
} catch {
    $message = "Could not stop Local AI.`r`n`r`n$($_.Exception.Message)"
    Write-Host $message -ForegroundColor Red
    if (-not $NoDialogs) { try {
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.MessageBox]::Show($message, 'Local AI', 'OK', 'Error') | Out-Null
    } catch { } }
    exit 1
}
