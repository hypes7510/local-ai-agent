param([ValidatePattern('^$|^[a-fA-F0-9]{32}$')][string]$ExpectedRequestId = '')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$pendingPath = Join-Path $PSScriptRoot 'run\pending-replacement.json'
$lock = $null
$script:replacementRequestId = ''

function Assert-ReplacementManagedPath {
    param([string]$Path)
    $rootPath = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
    $cursor = [IO.Path]::GetFullPath($Path)
    if ($cursor.StartsWith('\\') -or ($cursor -ine $rootPath -and -not $cursor.StartsWith($rootPath+'\',[StringComparison]::OrdinalIgnoreCase))) {
        throw 'A replacement worker path is outside this installation.'
    }
    while ($cursor) {
        if ((Test-Path -LiteralPath $cursor) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Replacement worker paths must not be reparse points.'
        }
        $parent = Split-Path -Parent $cursor
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }
}

function Read-ReplacementJson {
    param([string]$Path)
    Assert-ReplacementManagedPath $Path
    if ((Get-Item -LiteralPath $Path).Length -gt 8MB) { throw 'A replacement settings file is too large.' }
    Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Write-ReplacementStatus {
    param([string]$Status, [string]$Message, [object]$Details)
    $statusPath = Join-Path $PSScriptRoot 'logs\replacement-latest.json'
    Assert-ReplacementManagedPath $statusPath
    Write-LocalAIJson -Path $statusPath -Value ([ordered]@{
        Status=$Status;Message=$Message;Details=$Details;RequestId=$script:replacementRequestId;UpdatedUtc=[DateTime]::UtcNow.ToString('o')
    })
}

try {
    $libraryPath = Join-Path $PSScriptRoot 'ModelLibrary.ps1'
    Assert-ReplacementManagedPath $libraryPath
    . $libraryPath
    Assert-ReplacementManagedPath $pendingPath
    if (-not (Test-Path -LiteralPath $pendingPath -PathType Leaf)) { exit 0 }
    Assert-ReplacementManagedPath (Join-Path $PSScriptRoot 'logs')
    New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot 'logs') -Force | Out-Null
    $lockPath = Join-Path $PSScriptRoot 'run\replacement.lock'
    Assert-ReplacementManagedPath $lockPath
    $lockDeadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        try { $lock = New-Object IO.FileStream($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
        catch { if ([DateTime]::UtcNow -ge $lockDeadline) { exit 0 }; Start-Sleep -Milliseconds 250 }
    } until ($null -ne $lock)
    if (-not (Test-Path -LiteralPath $pendingPath -PathType Leaf)) { exit 0 }
    $request = Read-ReplacementJson $pendingPath
    if ($request.SchemaVersion -ne 1) { throw 'Unsupported pending replacement request.' }
    if ([string]$request.RequestId -notmatch '^[a-fA-F0-9]{32}$') { throw 'The replacement request identity is invalid.' }
    if ($ExpectedRequestId -and [string]$request.RequestId -cne $ExpectedRequestId) { exit 0 }
    $script:replacementRequestId = [string]$request.RequestId
    $plan = $request.Plan
    $state = Read-ReplacementJson (Join-Path $PSScriptRoot 'run\server.json')
    $expectedPid = [int]$state.pid
    $expectedStart = [string]$state.startTimeUtc
    $deadline = [DateTime]::UtcNow.AddMinutes(25)
    Write-ReplacementStatus 'WaitingForModel' 'Previous models are being kept until the selected model passes its load test.' $null
    $ready = $false
    while (-not $ready) {
        if (-not (Test-Path -LiteralPath $pendingPath -PathType Leaf)) { exit 0 }
        $currentRequest = Read-ReplacementJson $pendingPath
        if ($currentRequest.RequestId -ne $request.RequestId) { exit 0 }
        $config = Read-ReplacementJson (Join-Path $PSScriptRoot 'config.json')
        $currentState = Read-ReplacementJson (Join-Path $PSScriptRoot 'run\server.json')
        if ($config.modelPath -ine $plan.KeepModelPath -or $currentState.pid -ne $expectedPid -or
            $currentState.startTimeUtc -ne $expectedStart) { throw 'The selected or running model changed. No previous models were removed.' }
        $process = Get-Process -Id $expectedPid -ErrorAction Stop
        if ($process.Path -ine $config.serverPath -or
            $process.StartTime.ToUniversalTime().ToString('o') -ne $expectedStart) { throw 'The selected model stopped before removal.' }
        $baseUrl = 'http://127.0.0.1:' + [int]$config.port
        try { $ready = (Invoke-RestMethod -Uri ($baseUrl+'/health') -TimeoutSec 3).status -eq 'ok' }
        catch { $ready = $false }
        if ([DateTime]::UtcNow -ge $deadline) { throw 'The model load timed out. Previous models were kept.' }
        if (-not $ready) { Start-Sleep -Seconds 3 }
    }
    Write-ReplacementStatus 'TestingModel' 'Checking that the new model can generate a response before removing previous models.' $null
    $body = @{
        model=$plan.KeepModelName
        messages=@(@{role='user';content='Reply with the word READY.'})
        stream=$false;max_tokens=64;temperature=0.2
    } | ConvertTo-Json -Depth 6
    $reply = Invoke-RestMethod -Method Post -Uri ($baseUrl+'/v1/chat/completions') -ContentType 'application/json' -Body $body -TimeoutSec 180
    if (-not $reply.choices -or $reply.choices.Count -lt 1) { throw 'The replacement model returned no response. Previous models were kept.' }
    $message = $reply.choices[0].message
    $text = ''
    foreach ($name in @('content','reasoning_content')) {
        if ($message.PSObject.Properties.Name -contains $name) { $text += [string]$message.$name }
    }
    if ([string]::IsNullOrWhiteSpace($text)) { throw 'The replacement model did not generate any text. Previous models were kept.' }
    # The removal function independently rechecks process identity, selected model,
    # API identity, and every exact managed file before it removes anything.
    $currentRequest = Read-ReplacementJson $pendingPath
    if ($currentRequest.RequestId -ne $request.RequestId) { exit 0 }
    $result = Invoke-LocalAIModelRemoval -Root $PSScriptRoot -Plan $plan -ExpectedRequestId $request.RequestId
    Write-ReplacementStatus 'Completed' 'Previous installed models were removed. The imported model is the remaining choice.' $result
    $archive = Join-Path $PSScriptRoot ('logs\replacement-completed-' + $request.RequestId + '.json')
    $archiveLock = Open-LocalAILibraryLock -Root $PSScriptRoot
    try {
        Assert-ReplacementManagedPath $archive
        if (Test-Path -LiteralPath $pendingPath -PathType Leaf) {
            $latest = Read-ReplacementJson $pendingPath
            if ([string]$latest.RequestId -ceq [string]$request.RequestId) {
                Move-Item -LiteralPath $pendingPath -Destination $archive
            }
        }
    } finally { $archiveLock.Dispose() }
} catch {
    try { Write-ReplacementStatus 'Deferred' $_.Exception.Message $null } catch { }
    exit 1
} finally {
    if ($null -ne $lock) { $lock.Dispose() }
}
