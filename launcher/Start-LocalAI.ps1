param([switch]$NoBrowser, [switch]$NoDialogs, [switch]$RequireIdle)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Quote-NativeArgument([string]$Value) {
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

try {
    $config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'config.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $serverPath = (Get-Item -LiteralPath $config.serverPath).FullName
    $modelPath = (Get-Item -LiteralPath $config.modelPath).FullName
    $port = [int]$config.port
    if ($port -lt 1 -or $port -gt 65535) { throw 'The configured port must be between 1 and 65535.' }
    foreach ($property in @('contextLength', 'cpuThreads', 'fitTargetMB')) {
        if ([int]$config.$property -lt 1) { throw "Invalid setting: $property" }
    }
    if ([int]$config.cpuMoeLayers -lt 0) { throw 'cpuMoeLayers must be zero or greater.' }
    $reasoningBudget = 1024
    if ($config.PSObject.Properties.Name -contains 'reasoningBudget') {
        $reasoningBudget = [int]$config.reasoningBudget
        if ($reasoningBudget -lt 0) { throw 'reasoningBudget must be zero or greater.' }
    }
    $reasoningMode = 'auto'
    if ($config.PSObject.Properties.Name -contains 'reasoningMode') { $reasoningMode = [string]$config.reasoningMode }
    if ($reasoningMode -notin @('on','off','auto')) { throw 'Invalid reasoning mode.' }
    $flashAttention = 'on'; $cacheTypeK = 'q8_0'; $cacheTypeV = 'q8_0'; $loadMode = 'none'
    if ($config.PSObject.Properties.Name -contains 'flashAttention') { $flashAttention = [string]$config.flashAttention }
    if ($config.PSObject.Properties.Name -contains 'cacheTypeK') { $cacheTypeK = [string]$config.cacheTypeK }
    if ($config.PSObject.Properties.Name -contains 'cacheTypeV') { $cacheTypeV = [string]$config.cacheTypeV }
    if ($config.PSObject.Properties.Name -contains 'loadMode') { $loadMode = [string]$config.loadMode }
    if ($flashAttention -notin @('on','off','auto') -or $loadMode -notin @('none','auto','mmap')) { throw 'Invalid model load settings.' }
    if ($cacheTypeK -notin @('f16','q8_0','q4_0') -or $cacheTypeV -notin @('f16','q8_0','q4_0')) { throw 'Invalid model cache settings.' }
    $batchSize = 256; $microBatchSize = 128; $cacheRamMiB = $null
    if ($config.PSObject.Properties.Name -contains 'batchSize') { $batchSize = [int]$config.batchSize }
    if ($config.PSObject.Properties.Name -contains 'microBatchSize') { $microBatchSize = [int]$config.microBatchSize }
    if ($config.PSObject.Properties.Name -contains 'cacheRamMiB') { $cacheRamMiB = [int]$config.cacheRamMiB }
    if ($batchSize -lt 128 -or $batchSize -gt 2048 -or $microBatchSize -lt 64 -or $microBatchSize -gt $batchSize) { throw 'Invalid model batch sizes.' }
    if ($null -ne $cacheRamMiB -and ($cacheRamMiB -lt 0 -or $cacheRamMiB -gt 32768)) { throw 'Invalid RAM prompt cache size.' }
    $fingerprintText = [ordered]@{
        modelPath=$modelPath.ToLowerInvariant();modelName=[string]$config.modelName
        context=[int]$config.contextLength;threads=[int]$config.cpuThreads
        cpuMoe=[int]$config.cpuMoeLayers;gpu=[string]$config.gpuLayers
        fit=[int]$config.fitTargetMB;reasoning=$reasoningBudget;reasoningMode=$reasoningMode
        flash=$flashAttention;cacheK=$cacheTypeK;cacheV=$cacheTypeV;loadMode=$loadMode
    } | ConvertTo-Json -Compress
    if ($batchSize -ne 256 -or $microBatchSize -ne 128) { $fingerprintText += '|batch=' + $batchSize + ',micro=' + $microBatchSize }
    if ($null -ne $cacheRamMiB) { $fingerprintText += '|cacheRamMiB=' + $cacheRamMiB }
    $fingerprintHasher = [Security.Cryptography.SHA256]::Create()
    $chatTemplatePath = $null
    if ($config.PSObject.Properties.Name -contains 'chatTemplateFile' -and $config.chatTemplateFile) {
        $templateName = [string]$config.chatTemplateFile
        if ($templateName -cnotmatch '^[a-zA-Z0-9][a-zA-Z0-9._-]*\.jinja$') { throw 'Invalid chat template filename.' }
        $chatTemplatePath = (Get-Item -LiteralPath (Join-Path $PSScriptRoot ('Templates\' + $templateName))).FullName
        $fingerprintText += '|' + [IO.File]::ReadAllText($chatTemplatePath)
    }
    try { $configurationHash = [BitConverter]::ToString($fingerprintHasher.ComputeHash([Text.Encoding]::UTF8.GetBytes($fingerprintText))).Replace('-','') }
    finally { $fingerprintHasher.Dispose() }
    $url = "http://127.0.0.1:$port/"
    $runDirectory = Join-Path $PSScriptRoot 'run'
    $logDirectory = Join-Path $PSScriptRoot 'logs'
    New-Item -ItemType Directory -Path $runDirectory, $logDirectory -Force | Out-Null
    $statePath = Join-Path $runDirectory 'server.json'
    $managedProcess = $null

    if (Test-Path -LiteralPath $statePath) {
        try {
            $saved = Get-Content -LiteralPath $statePath -Raw -Encoding UTF8 | ConvertFrom-Json
            $candidate = Get-Process -Id ([int]$saved.pid) -ErrorAction Stop
            if ($candidate.Path -ieq $serverPath -and
                $candidate.StartTime.ToUniversalTime().ToString('o') -eq $saved.startTimeUtc) {
                $managedProcess = $candidate
            }
        } catch { }
        if ($null -ne $managedProcess) {
            $sameConfiguration = $false
            if ($saved.PSObject.Properties.Name -contains 'configurationHash') {
                $sameConfiguration = $saved.configurationHash -eq $configurationHash
            } else {
                # Upgrade a running session made by the original launcher without reloading its model.
                $processInfo = Get-CimInstance Win32_Process -Filter ("ProcessId = " + $managedProcess.Id)
                $modelMatch = [regex]::Match([string]$processInfo.CommandLine, '(?i)"?--model"?\s+"([^"]+)"')
                $sameConfiguration = $modelMatch.Success -and $modelMatch.Groups[1].Value -ieq $modelPath
            }
            if (-not $sameConfiguration) {
                if ($RequireIdle) {
                    $idleDeadline = [DateTime]::UtcNow.AddSeconds(12)
                    $idle = $false
                    do {
                        try {
                            $slots = Invoke-RestMethod -Uri ($url + 'slots') -TimeoutSec 3
                            $slotStates = @($slots | Where-Object { $null -ne $_ -and $_.PSObject.Properties.Name -contains 'is_processing' })
                            $idle = $slotStates.Count -gt 0 -and @($slotStates | Where-Object { $_.is_processing -ne $false }).Count -eq 0
                        } catch { $idle = $false }
                        if (-not $idle) { Start-Sleep -Milliseconds 500 }
                    } until ($idle -or [DateTime]::UtcNow -ge $idleDeadline)
                    if (-not $idle) {
                        throw 'The running model is handling another request. Wait for it to finish before switching models.'
                    }
                }
                Write-Host 'Switching to the selected model...'
                Stop-Process -InputObject $managedProcess -Force
                if (-not $managedProcess.WaitForExit(5000)) { throw 'The previous model did not stop.' }
                $managedProcess = $null
            }
        }
        if ($null -eq $managedProcess) { Remove-Item -LiteralPath $statePath -Force }
    }

    if ($null -eq $managedProcess) {
        if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) {
            throw "Port $port is already in use by another process. That process was left alone."
        }
        $serverDirectory = Split-Path -Parent $serverPath
        $cudaDirectory = Join-Path $serverDirectory 'cuda_v13'
        $cudaBackendPath = Join-Path $cudaDirectory 'ggml-cuda.dll'
        if (-not (Test-Path -LiteralPath $cudaBackendPath -PathType Leaf)) {
            throw "The CUDA backend was not found at $cudaBackendPath."
        }
        $env:GGML_BACKEND_PATH = $cudaBackendPath
        $env:PATH = "$cudaDirectory;$serverDirectory;$env:PATH"
        $webDirectory = Join-Path $PSScriptRoot 'web'
        if (-not (Test-Path -LiteralPath (Join-Path $webDirectory 'index.html') -PathType Leaf)) {
            throw "The chat interface was not found in $webDirectory."
        }
        $serverArguments = @(
            '--model', $modelPath, '--alias', [string]$config.modelName,
            '--host', '127.0.0.1', '--port', [string]$port,
            '--ctx-size', [string]$config.contextLength,
            '--threads', [string]$config.cpuThreads,
            '--threads-batch', [string]$config.cpuThreads,
            '--load-mode', $loadMode,
            '--batch-size', [string]$batchSize, '--ubatch-size', [string]$microBatchSize,
            '--gpu-layers', [string]$config.gpuLayers,
            '--n-cpu-moe', [string]$config.cpuMoeLayers,
            '--flash-attn', $flashAttention, '--cache-type-k', $cacheTypeK, '--cache-type-v', $cacheTypeV,
            '--parallel', '1', '--fit', 'on', '--fit-target', [string]$config.fitTargetMB,
            '--reasoning-format', 'deepseek', '--reasoning-budget', [string]$reasoningBudget,
            '--reasoning', $reasoningMode,
            '--jinja', '--path', $webDirectory
        )
        if ($null -ne $cacheRamMiB) { $serverArguments += @('--cache-ram', [string]$cacheRamMiB) }
        if ($chatTemplatePath) { $serverArguments += @('--chat-template-file', $chatTemplatePath) }
        $argumentLine = ($serverArguments | ForEach-Object { Quote-NativeArgument $_ }) -join ' '
        $managedProcess = Start-Process -FilePath $serverPath -ArgumentList $argumentLine `
            -WorkingDirectory $serverDirectory -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput (Join-Path $logDirectory 'server.stdout.log') `
            -RedirectStandardError (Join-Path $logDirectory 'server.stderr.log')
    }
    @{
        pid = $managedProcess.Id
        serverPath = $serverPath
        modelPath = $modelPath
        configurationHash = $configurationHash
        startTimeUtc = $managedProcess.StartTime.ToUniversalTime().ToString('o')
    } | ConvertTo-Json | Set-Content -LiteralPath $statePath -Encoding UTF8

    # Wait only for the HTTP listener, not for the large model to finish loading.
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $managedProcess.Refresh()
        if ($managedProcess.HasExited) {
            throw "The model server exited. See the logs in $logDirectory."
        }
        $client = New-Object System.Net.Sockets.TcpClient
        try {
            $connection = $client.ConnectAsync('127.0.0.1', $port)
            $listening = $connection.Wait(250) -and $client.Connected
        } catch { $listening = $false } finally { $client.Dispose() }
        if (-not $listening) { Start-Sleep -Milliseconds 250 }
    } until ($listening -or [DateTime]::UtcNow -ge $deadline)

    $pendingReplacement = Join-Path $PSScriptRoot 'run\pending-replacement.json'
    if (Test-Path -LiteralPath $pendingReplacement -PathType Leaf) {
        $replacementScript = Join-Path $PSScriptRoot 'Complete-ModelReplacement.ps1'
        if (-not (Test-Path -LiteralPath $replacementScript -PathType Leaf)) { throw 'The model replacement helper is missing.' }
        $workerArguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ' + (Quote-NativeArgument $replacementScript)
        $workerPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        Start-Process -FilePath $workerPowerShell -ArgumentList $workerArguments -WindowStyle Hidden | Out-Null
    }
    if (-not $NoBrowser) { Start-Process $url }
    Write-Host "Local AI is starting at $url. The first model load can take a little time."
} catch {
    $message = "Could not start Local AI.`r`n`r`n$($_.Exception.Message)"
    if ($NoDialogs) {
        [Console]::Error.WriteLine($message)
        exit 1
    }
    Write-Host $message -ForegroundColor Red
    try {
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.MessageBox]::Show($message, 'Local AI', 'OK', 'Error') | Out-Null
    } catch { }
    exit 1
}

