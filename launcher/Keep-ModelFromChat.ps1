param(
    [Parameter(Mandatory=$true)][string]$Root,
    [Parameter(Mandatory=$true)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$')][string]$ProfileId,
    [Parameter(Mandatory=$true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedConfigurationHash
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-StrictMode -Version Latest
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
$keepLock = $null
$scheduleLock = $null
$requestId = ''
$rootPath = [IO.Path]::GetFullPath($Root).TrimEnd('\')

function Assert-ChatKeepPath {
    param([string]$Path)
    $cursor = [IO.Path]::GetFullPath($Path)
    if ($cursor.StartsWith('\\') -or ($cursor -ine $rootPath -and -not $cursor.StartsWith($rootPath+'\',[StringComparison]::OrdinalIgnoreCase))) {
        throw 'A model cleanup path is outside this installation.'
    }
    while ($cursor) {
        if ((Test-Path -LiteralPath $cursor) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Model cleanup paths must not be reparse points.'
        }
        $parent = Split-Path -Parent $cursor
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }
}

function Assert-ChatKeepRequest {
    $configPath = Join-Path $rootPath 'config.json'
    $pendingPath = Join-Path $rootPath 'run\pending-replacement.json'
    Assert-ChatKeepPath $configPath
    Assert-ChatKeepPath $pendingPath
    if ((Get-LocalAIFileSha256 -Path $configPath) -ine $ExpectedConfigurationHash) {
        throw 'The model settings changed while cleanup was being scheduled.'
    }
    if ((Get-Item -LiteralPath $pendingPath).Length -gt 8MB) { throw 'The pending cleanup request is too large.' }
    $pending = Get-Content -LiteralPath $pendingPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ([string]$pending.RequestId -cne $requestId -or [string]$pending.Plan.KeepProfileId -cne $ProfileId) {
        throw 'The cleanup request was cancelled or replaced by another request.'
    }
}

function ConvertTo-ChatKeepArgument {
    param([string]$Value)
    $quoted = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    '"' + [regex]::Replace($quoted, '(\\+)$', '$1$1') + '"'
}

try {
    if (-not (Test-Path -LiteralPath $rootPath -PathType Container) -or $rootPath -match '^[A-Za-z]:$') {
        throw 'Choose a Local AI installation folder.'
    }
    foreach ($path in @($rootPath,(Join-Path $rootPath 'run'),(Join-Path $rootPath 'logs'),
        (Join-Path $rootPath 'ModelLibrary.ps1'),(Join-Path $rootPath 'Complete-ModelReplacement.ps1'),
        (Join-Path $rootPath ('Profiles\'+$ProfileId+'.json')))) { Assert-ChatKeepPath $path }
    . (Join-Path $rootPath 'ModelLibrary.ps1')
    $parameters = (Get-Command Set-LocalAIReplacementRequest).Parameters
    foreach ($name in @('ExpectedConfigurationHash','ExpectedProfileId','PassThruRequest')) {
        if (-not $parameters.ContainsKey($name)) { throw 'The model library needs guarded keep-only request support.' }
    }
    New-Item -ItemType Directory -Path (Join-Path $rootPath 'run') -Force | Out-Null
    $keepLockPath = Join-Path $rootPath 'run\chat-keep.lock'
    Assert-ChatKeepPath $keepLockPath
    try { $keepLock = [IO.File]::Open($keepLockPath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None) }
    catch { throw 'Another keep-only request is being scheduled. Try again shortly.' }
    $request = Set-LocalAIReplacementRequest -Root $rootPath -ProfilePath (Join-Path $rootPath ('Profiles\'+$ProfileId+'.json')) `
        -ExpectedConfigurationHash $ExpectedConfigurationHash -ExpectedProfileId $ProfileId -PassThruRequest
    if ($request -is [bool] -and -not $request) {
        [Console]::WriteLine('LOCALAI_KEEP_MODEL ' + (@{Requested=$false;RequestId='';KeepProfileId=$ProfileId;WorkerPid=$null;Status='AlreadyOnlyModel'} | ConvertTo-Json -Compress))
        exit 0
    }
    $requestId = [string]$request.RequestId
    if ($requestId -notmatch '^[a-fA-F0-9]{32}$' -or [string]$request.Plan.KeepProfileId -cne $ProfileId) {
        throw 'The model library returned an invalid cleanup request.'
    }
    $scheduleLock = Open-LocalAILibraryLock -Root $rootPath
    Assert-ChatKeepRequest
    $workerScript = Join-Path $rootPath 'Complete-ModelReplacement.ps1'
    $workerTokens = $null; $workerErrors = $null
    $workerAst = [Management.Automation.Language.Parser]::ParseFile($workerScript,[ref]$workerTokens,[ref]$workerErrors)
    if ($workerErrors.Count -or -not $workerAst.ParamBlock -or
        @($workerAst.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'ExpectedRequestId' }).Count -ne 1) {
        throw 'The cleanup worker needs request-specific launch support.'
    }
    $workerShell = Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe'
    $workerArguments = @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$workerScript,'-ExpectedRequestId',$requestId)
    $argumentLine = ($workerArguments | ForEach-Object { ConvertTo-ChatKeepArgument $_ }) -join ' '
    # Match Start-LocalAI's detached native worker launch. The worker anchors its
    # paths at PSScriptRoot and writes status to logs/replacement-latest.json.
    $worker = Start-Process -FilePath $workerShell -ArgumentList $argumentLine -WindowStyle Hidden -PassThru
    Assert-ChatKeepRequest
    $scheduleLock.Dispose(); $scheduleLock = $null
    [Console]::WriteLine('LOCALAI_KEEP_MODEL ' + (@{
        Requested=$true;RequestId=$requestId;KeepProfileId=$ProfileId;WorkerPid=$worker.Id
        KeepModelName=[string]$request.Plan.KeepModelName;Status='Scheduled'
    } | ConvertTo-Json -Compress))
} catch {
    $failure = $_.Exception.Message
    if ($scheduleLock) { $scheduleLock.Dispose(); $scheduleLock = $null }
    if ($requestId -and (Get-Command Clear-LocalAIReplacementRequest -ErrorAction SilentlyContinue)) {
        $cancelLock = $null
        try {
            $cancelLock = Open-LocalAILibraryLock -Root $rootPath
            $pendingPath = Join-Path $rootPath 'run\pending-replacement.json'
            Assert-ChatKeepPath $pendingPath
            if (Test-Path -LiteralPath $pendingPath -PathType Leaf) {
                $pending = Get-Content -LiteralPath $pendingPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ([string]$pending.RequestId -ceq $requestId) {
                    Clear-LocalAIReplacementRequest -Root $rootPath -Reason 'The chat cleanup request could not be scheduled.' -LibraryLockHeld
                }
            }
        } catch { } finally { if ($cancelLock) { $cancelLock.Dispose() } }
    }
    [Console]::Error.WriteLine($failure)
    exit 1
} finally {
    if ($scheduleLock) { $scheduleLock.Dispose() }
    if ($keepLock) { $keepLock.Dispose() }
}
