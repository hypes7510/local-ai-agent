$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ModelFiles.ps1')
. (Join-Path $PSScriptRoot 'ModelRemoval.ps1')

function Write-LocalAIJson {
    param([string]$Path, [object]$Value)
    $temporary = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    $json = $Value | ConvertTo-Json -Depth 12
    [IO.File]::WriteAllText($temporary, $json, (New-Object Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $temporary -Destination $Path -Force
}

function Get-LocalAIProfileId {
    param([string]$Value)
    $hasher = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value))
        return ([BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()).Substring(0, 20)
    } finally { $hasher.Dispose() }
}

function Get-LocalAIFileSha256 {
    param([Parameter(Mandatory=$true)][string]$Path)
    $stream = [IO.File]::OpenRead($Path)
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') }
        finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
}

function Initialize-LocalAIModelLibrary {
    param([Parameter(Mandatory=$true)][string]$Root)
    $rootPath = (Get-Item -LiteralPath $Root).FullName
    $profileDirectory = Join-Path $rootPath 'Profiles'
    New-Item -ItemType Directory -Path $profileDirectory -Force | Out-Null
    $configPath = Join-Path $rootPath 'config.json'
    $config = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not (Test-Path -LiteralPath $config.modelPath -PathType Leaf)) { return }
    $existing = @(Get-LocalAIModelProfiles -Root $rootPath)
    if (@($existing | Where-Object { $_.ModelPath -ieq $config.modelPath }).Count) { return }
    $model = Get-Item -LiteralPath $config.modelPath
    $profileSettings = $config | ConvertTo-Json -Depth 12 | ConvertFrom-Json
    foreach ($default in @(@('flashAttention','on'),@('cacheTypeK','q8_0'),@('cacheTypeV','q8_0'),@('loadMode','none'))) {
        if ($profileSettings.PSObject.Properties.Name -notcontains $default[0]) {
            $profileSettings | Add-Member -NotePropertyName $default[0] -NotePropertyValue $default[1]
        }
    }
    $id = Get-LocalAIProfileId -Value $model.FullName.ToLowerInvariant()
    $profile = [ordered]@{
        SchemaVersion = 1
        Id = $id
        DisplayName = [string]$config.modelName
        Architecture = 'Existing tested model'
        ModelPath = $model.FullName
        ModelBytes = $model.Length
        ModelFiles = @($model.FullName)
        CreatedUtc = [DateTime]::UtcNow.ToString('o')
        Settings = $profileSettings
        SourceFiles = @()
    }
    Write-LocalAIJson -Path (Join-Path $profileDirectory ($id + '.json')) -Value $profile
}

function Get-LocalAIModelProfiles {
    param([Parameter(Mandatory=$true)][string]$Root)
    $directory = Join-Path $Root 'Profiles'
    if (-not (Test-Path -LiteralPath $directory -PathType Container)) { return }
    foreach ($file in Get-ChildItem -LiteralPath $directory -Filter '*.json' -File | Sort-Object Name) {
        try {
            $profile = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($profile.SchemaVersion -ne 1 -or -not $profile.Settings -or
                -not (Test-Path -LiteralPath $profile.ModelPath -PathType Leaf)) { continue }
            $profile | Add-Member -NotePropertyName ProfilePath -NotePropertyValue $file.FullName -Force
            $profile
        } catch { Write-Verbose "Skipping unreadable model profile: $($file.Name)" }
    }
}

function Set-LocalAIModelProfile {
    param([Parameter(Mandatory=$true)][string]$Root, [Parameter(Mandatory=$true)][string]$ProfilePath,
        [string]$ExpectedConfigurationHash = '')
    $rootPath = (Get-Item -LiteralPath $Root).FullName
    $profileLock = Open-LocalAILibraryLock -Root $rootPath
    try {
    $configPath = Join-Path $rootPath 'config.json'
    if ($ExpectedConfigurationHash -and (Get-LocalAIFileSha256 -Path $configPath) -ine $ExpectedConfigurationHash) {
        throw 'The selected model changed in another window. Refresh the model list and try again.'
    }
    $profileFile = Get-Item -LiteralPath $ProfilePath
    $profileRoot = (Get-Item -LiteralPath (Join-Path $rootPath 'Profiles')).FullName
    if ($profileFile.DirectoryName -ine $profileRoot) { throw 'Select a profile from this Local AI installation.' }
    $profile = Get-Content -LiteralPath $profileFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($profile.SchemaVersion -ne 1 -or -not $profile.Settings) { throw 'This model profile is not supported.' }
    $modelPath = (Get-Item -LiteralPath $profile.ModelPath).FullName
    $modelsPrefix = (Get-Item -LiteralPath (Join-Path $rootPath 'Models')).FullName.TrimEnd('\') + '\'
    if (-not $modelPath.StartsWith($modelsPrefix, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetExtension($modelPath) -ine '.gguf') {
        throw 'This profile does not point to an imported GGUF model.'
    }
    $null = Get-LocalAIModelInfo -Path $modelPath
    $config = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
    # Keep the installed runtime and local API address; a model profile only selects model settings.
    $allowed = @('modelName','contextLength','cpuThreads','cpuMoeLayers','gpuLayers',
        'fitTargetMB','reasoningBudget','reasoningMode','flashAttention','cacheTypeK','cacheTypeV','loadMode','chatTemplateFile','compactChatPrompt','chatMaxOutputTokens',
        'batchSize','microBatchSize','cacheRamMiB')
    $config.PSObject.Properties.Remove('chatTemplateFile')
    $config.PSObject.Properties.Remove('compactChatPrompt')
    $config.PSObject.Properties.Remove('reasoningMode')
    $config.PSObject.Properties.Remove('chatMaxOutputTokens')
    $config.PSObject.Properties.Remove('batchSize')
    $config.PSObject.Properties.Remove('microBatchSize')
    $config.PSObject.Properties.Remove('cacheRamMiB')
    foreach ($name in $allowed) {
        if ($profile.Settings.PSObject.Properties.Name -contains $name) {
            $config | Add-Member -NotePropertyName $name -NotePropertyValue $profile.Settings.$name -Force
        }
    }
    $config.modelPath = $modelPath
    $config | Add-Member -NotePropertyName profileId -NotePropertyValue $profile.Id -Force
    $backupDirectory = Join-Path $rootPath 'Profiles\Backups'
    New-Item -ItemType Directory -Path $backupDirectory -Force | Out-Null
    $backupName = 'config-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffffff') + '.json'
    Copy-Item -LiteralPath $configPath -Destination (Join-Path $backupDirectory $backupName)
    Write-LocalAIJson -Path $configPath -Value $config
    $pendingPath = Join-Path $rootPath 'run\pending-replacement.json'
    if (Test-Path -LiteralPath $pendingPath -PathType Leaf) {
        try {
            $pending = Get-Content -LiteralPath $pendingPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($pending.Plan.KeepProfileId -ne $profile.Id) {
                Clear-LocalAIReplacementRequest -Root $rootPath -Reason 'A different model was selected.' -LibraryLockHeld
            }
        } catch { Write-Verbose 'A stale replacement request could not be archived. Removal will recheck the selected model before proceeding.' }
    }
    $profile | Add-Member -NotePropertyName ProfilePath -NotePropertyValue $profileFile.FullName -Force
    return $profile
    } finally { $profileLock.Dispose() }
}

function Open-LocalAILibraryLock {
    param([string]$Root)
    $run = Join-Path $Root 'run'
    New-Item -ItemType Directory -Path $run -Force | Out-Null
    $lockPath = Join-Path $run 'library.lock'
    foreach ($path in @($run,$lockPath)) {
        if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The model library lock must not be a reparse point.'
        }
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        try { return (New-Object IO.FileStream($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)) }
        catch { if ([DateTime]::UtcNow -ge $deadline) { throw 'Model cleanup is finishing. Try again in a moment.' }; Start-Sleep -Milliseconds 100 }
    } while ($true)
}

function Clear-LocalAIReplacementRequest {
    param([string]$Root, [string]$Reason, [switch]$LibraryLockHeld)
    $requestLock = $null
    if (-not $LibraryLockHeld) { $requestLock = Open-LocalAILibraryLock -Root $Root }
    try {
    $pendingPath = Join-Path $Root 'run\pending-replacement.json'
    if (-not (Test-Path -LiteralPath $pendingPath -PathType Leaf)) { return }
    $logs = Join-Path $Root 'logs'
    New-Item -ItemType Directory -Path $logs -Force | Out-Null
    $archive = Join-Path $logs ('replacement-cancelled-' + [guid]::NewGuid().ToString('N') + '.json')
    Move-Item -LiteralPath $pendingPath -Destination $archive
    Write-Verbose $Reason
    } finally { if ($requestLock) { $requestLock.Dispose() } }
}

function Set-LocalAIReplacementRequest {
    param([string]$Root, [string]$ProfilePath, [string]$ExpectedConfigurationHash = '', [string]$ExpectedProfileId = '', [switch]$PassThruRequest)
    $requestLock = Open-LocalAILibraryLock -Root $Root
    try {
    if ($ExpectedConfigurationHash) {
        $configPath = Join-Path $Root 'config.json'
        if ((Get-LocalAIFileSha256 -Path $configPath) -ine $ExpectedConfigurationHash) {
            throw 'The selected model changed. Refresh the model list and try again.'
        }
        $config = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ([string]$config.profileId -ine $ExpectedProfileId) { throw 'Load the model you want to keep first.' }
        if (Test-Path -LiteralPath (Join-Path $Root 'run\pending-replacement.json') -PathType Leaf) {
            throw 'A previous model removal request is already pending.'
        }
    }
    $plan = Get-LocalAIModelRemovalPlan -Root $Root -KeepProfilePath $ProfilePath
    if (@($plan.ProfilePaths).Count -eq 0) {
        Clear-LocalAIReplacementRequest -Root $Root -Reason 'There are no previous models to remove.' -LibraryLockHeld
        return $false
    }
    $run = Join-Path $Root 'run'
    New-Item -ItemType Directory -Path $run -Force | Out-Null
    $request = [ordered]@{
        SchemaVersion=1;RequestId=[guid]::NewGuid().ToString('N')
        RequestedUtc=[DateTime]::UtcNow.ToString('o');Plan=$plan
    }
    Write-LocalAIJson -Path (Join-Path $run 'pending-replacement.json') -Value $request
    if ($PassThruRequest) { return [pscustomobject]$request }
    return $true
    } finally { $requestLock.Dispose() }
}

function New-LocalAIModelSettings {
    param([object]$Info, [object]$BaseConfig)
    $ram = [double](Get-CimInstance Win32_OperatingSystem).TotalVisibleMemorySize * 1KB
    [double]$vram = 12GB
    try {
        $smi = Get-Command nvidia-smi.exe -ErrorAction Stop
        $vramLine = @(& $smi.Source --query-gpu=memory.total --format=csv,noheader,nounits 2>$null)[0]
        $vram = [double]::Parse($vramLine.Trim(), [Globalization.CultureInfo]::InvariantCulture) * 1MB
    } catch { }
    [double]$weightBudget = [math]::Max([double](512MB), [double]($vram * 0.75 - 1.25GB))
    [double]$cpuBudget = $ram - [math]::Max([double](12GB), [double]($ram * 0.20))
    [int]$cpuLayers = 0
    [double]$cpuExperts = 0
    [double]$expertTotal = 0
    foreach ($value in $Info.ExpertBytesByLayer.Values) { $expertTotal += [double]$value }
    if ($Info.ExpertCount -gt 0 -and $expertTotal -gt 0) {
        while (($Info.TotalBytes - $cpuExperts) -gt $weightBudget -and $cpuLayers -lt $Info.BlockCount) {
            $key = [string]$cpuLayers
            if ($Info.ExpertBytesByLayer.Contains($key)) { $cpuExperts += [double]$Info.ExpertBytesByLayer[$key] }
            $cpuLayers++
        }
    }
    # The runtime also fits dense layers automatically; this is an initial capacity check.
    [double]$cpuWeightEstimate = [math]::Max($cpuExperts, [math]::Max([double]0, [double]($Info.TotalBytes - $weightBudget)))
    if ($cpuWeightEstimate + 1GB -gt $cpuBudget) {
        throw ('This model is too large for this PC to run reliably. Choose a smaller GGUF or a smaller quantization. Estimated model size: {0:N1} GB.' -f ($Info.TotalBytes / 1GB))
    }
    [ordered]@{
        modelPath = ''
        modelName = [string]$Info.DisplayName
        contextLength = 8192
        cpuThreads = [int]$BaseConfig.cpuThreads
        cpuMoeLayers = $cpuLayers
        gpuLayers = 'auto'
        fitTargetMB = 1024
        reasoningBudget = 1024
        flashAttention = 'auto'
        cacheTypeK = 'f16'
        cacheTypeV = 'f16'
        loadMode = 'none'
    }
}

function Invoke-LocalAIImportProgress {
    param([scriptblock]$Callback, [int]$Percent, [string]$Message)
    if ($Callback) { & $Callback ([pscustomobject]@{Percent=$Percent;Message=$Message}) | Out-Null }
}

function Import-LocalAIModel {
    param(
        [Parameter(Mandatory=$true)][string]$Path,
        [Parameter(Mandatory=$true)][string]$Root,
        [switch]$Activate,
        [switch]$ReplaceExisting,
        [scriptblock]$ProgressCallback
    )
    $rootPath = (Get-Item -LiteralPath $Root).FullName
    if ($ReplaceExisting) { $Activate = $true }
    Initialize-LocalAIModelLibrary -Root $rootPath
    Invoke-LocalAIImportProgress $ProgressCallback 0 'Checking the GGUF model and required files...'
    $info = Get-LocalAIModelInfo -Path $Path
    if ($info.Architecture -eq 'clip') { throw 'This is a vision projector, not a chat model. Select the main language model GGUF file.' }
    if ($info.DisplayName.Length -gt 160) { $info.DisplayName = $info.DisplayName.Substring(0,160) }
    $base = Get-Content -LiteralPath (Join-Path $rootPath 'config.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $settings = New-LocalAIModelSettings -Info $info -BaseConfig $base
    $sourceRecords = @($info.Files | ForEach-Object {
        $item = Get-Item -LiteralPath $_
        [pscustomobject]@{Path=$item.FullName;Length=$item.Length;LastWriteUtc=$item.LastWriteTimeUtc.ToString('o')}
    })
    $identity = ($sourceRecords | ForEach-Object { $_.Path.ToLowerInvariant() + '|' + $_.Length + '|' + $_.LastWriteUtc }) -join "`n"
    $id = Get-LocalAIProfileId -Value $identity
    $profiles = @(Get-LocalAIModelProfiles -Root $rootPath)
    $existing = $profiles | Where-Object { $_.Id -eq $id -or $_.ModelPath -ieq $info.PrimaryPath } | Select-Object -First 1
    if ($existing) {
        foreach ($modelFile in @($existing.ModelFiles)) {
            if (-not (Test-Path -LiteralPath $modelFile -PathType Leaf)) { throw 'An existing import is incomplete. Select the original download and import it again.' }
        }
        if ($Activate) { $existing = Set-LocalAIModelProfile -Root $rootPath -ProfilePath $existing.ProfilePath }
        $pendingReplacement = $false
        $replacementWarning = ''
        if ($ReplaceExisting) {
            try { $pendingReplacement = Set-LocalAIReplacementRequest -Root $rootPath -ProfilePath $existing.ProfilePath }
            catch {
                $replacementWarning = $_.Exception.Message
                try { Clear-LocalAIReplacementRequest -Root $rootPath -Reason 'Replacement could not be scheduled.' } catch { }
            }
        }
        elseif ($Activate) { Clear-LocalAIReplacementRequest -Root $rootPath -Reason 'Imported without requesting replacement.' }
        Invoke-LocalAIImportProgress $ProgressCallback 100 'This model is already in your library.'
        return [pscustomobject]@{ProfilePath=$existing.ProfilePath;ModelPath=$existing.ModelPath;DisplayName=$existing.DisplayName;AlreadyImported=$true;PendingReplacement=$pendingReplacement;ReplacementWarning=$replacementWarning}
    }
    $modelsRoot = Join-Path $rootPath 'Models'
    New-Item -ItemType Directory -Path $modelsRoot -Force | Out-Null
    $drive = Get-PSDrive -Name ([IO.Path]::GetPathRoot($modelsRoot).Substring(0,1)) -ErrorAction Stop
    if ($drive.Free -lt $info.TotalBytes + 256MB) { throw 'There is not enough free space on the model drive for this import.' }
    $safeName = [regex]::Replace([string]$info.DisplayName, '[^\p{L}\p{Nd}._ -]', '_').Trim([char[]]' .')
    if (-not $safeName) { $safeName = 'Model' }
    if ($safeName.Length -gt 56) { $safeName = $safeName.Substring(0,56).TrimEnd([char[]]' .') }
    $folderName = $safeName + '-' + $id
    $destination = Join-Path $modelsRoot $folderName
    $stage = Join-Path $modelsRoot ('.importing-' + [guid]::NewGuid().ToString('N'))
    if (Test-Path -LiteralPath $destination) { throw 'A model folder with this identity already exists. It was left unchanged.' }
    New-Item -ItemType Directory -Path $stage | Out-Null
    [long]$copied = 0
    $stopwatch = [Diagnostics.Stopwatch]::StartNew()
    $lastProgress = -1L
    $hashes = @{}
    try {
        $buffer = New-Object byte[] (4MB)
        foreach ($source in $sourceRecords) {
            $targetFile = Join-Path $stage ([IO.Path]::GetFileName($source.Path))
            $inputStream = $null; $outputStream = $null; $hasher = $null
            try {
                $inputStream = New-Object IO.FileStream($source.Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read, (4MB), [IO.FileOptions]::SequentialScan)
                $outputStream = New-Object IO.FileStream($targetFile, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None, (4MB), [IO.FileOptions]::SequentialScan)
                $hasher = [Security.Cryptography.SHA256]::Create()
                while (($count = $inputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    $outputStream.Write($buffer, 0, $count)
                    $null = $hasher.TransformBlock($buffer, 0, $count, $buffer, 0)
                    $copied += $count
                    if ($stopwatch.ElapsedMilliseconds - $lastProgress -ge 120) {
                        $lastProgress = $stopwatch.ElapsedMilliseconds
                        $percent = [math]::Min(97, [int]([double]$copied / $info.TotalBytes * 97))
                        Invoke-LocalAIImportProgress $ProgressCallback $percent ('Copying model: {0:N1} / {1:N1} GB' -f ($copied/1GB),($info.TotalBytes/1GB))
                    }
                }
                $null = $hasher.TransformFinalBlock((New-Object byte[] 0), 0, 0)
                $outputStream.Flush($true)
                if ($outputStream.Length -ne $source.Length) { throw 'The copied file size does not match the download.' }
                $hashes[[IO.Path]::GetFileName($source.Path)] = [BitConverter]::ToString($hasher.Hash).Replace('-','').ToLowerInvariant()
            } finally {
                if ($hasher) { $hasher.Dispose() }
                if ($outputStream) { $outputStream.Dispose() }
                if ($inputStream) { $inputStream.Dispose() }
            }
            [IO.File]::SetLastWriteTimeUtc($targetFile, [DateTime]::Parse($source.LastWriteUtc, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind))
        }
        Invoke-LocalAIImportProgress $ProgressCallback 98 'Checking the copied model...'
        $stagedPrimary = Join-Path $stage ([IO.Path]::GetFileName($info.PrimaryPath))
        $copiedInfo = Get-LocalAIModelInfo -Path $stagedPrimary
        if ($copiedInfo.TotalBytes -ne $info.TotalBytes -or $copiedInfo.Architecture -ne $info.Architecture) { throw 'The copied model did not pass validation.' }
        Invoke-LocalAIImportProgress $ProgressCallback 99 'Saving the model profile...'
        Move-Item -LiteralPath $stage -Destination $destination
        $modelPath = Join-Path $destination ([IO.Path]::GetFileName($info.PrimaryPath))
        $settings.modelPath = $modelPath
        $modelFiles = @($sourceRecords | ForEach-Object { Join-Path $destination ([IO.Path]::GetFileName($_.Path)) })
        $profile = [ordered]@{
            SchemaVersion=1; Id=$id; DisplayName=[string]$info.DisplayName
            Architecture=[string]$info.Architecture; ModelPath=$modelPath
            ModelBytes=[long]$info.TotalBytes; ModelFiles=$modelFiles
            CreatedUtc=[DateTime]::UtcNow.ToString('o'); Settings=$settings
            SourceFiles=$sourceRecords; SHA256=$hashes
        }
        $profilePath = Join-Path (Join-Path $rootPath 'Profiles') ($id + '.json')
        Write-LocalAIJson -Path $profilePath -Value $profile
        if ($Activate) { $null = Set-LocalAIModelProfile -Root $rootPath -ProfilePath $profilePath }
        $pendingReplacement = $false
        $replacementWarning = ''
        if ($ReplaceExisting) {
            try { $pendingReplacement = Set-LocalAIReplacementRequest -Root $rootPath -ProfilePath $profilePath }
            catch {
                $replacementWarning = $_.Exception.Message
                try { Clear-LocalAIReplacementRequest -Root $rootPath -Reason 'Replacement could not be scheduled.' } catch { }
            }
        }
        elseif ($Activate) { Clear-LocalAIReplacementRequest -Root $rootPath -Reason 'Imported without requesting replacement.' }
        try { Invoke-LocalAIImportProgress $ProgressCallback 100 'Model imported. Click Start Local AI when you want to load it.' }
        catch { Write-Verbose 'The import completed before the progress window closed.' }
        return [pscustomobject]@{ProfilePath=$profilePath;ModelPath=$modelPath;DisplayName=[string]$info.DisplayName;AlreadyImported=$false;PendingReplacement=$pendingReplacement;ReplacementWarning=$replacementWarning}
    } catch {
        # Only the brand-new staging directory belongs to this unfinished import.
        # Keep it for inspection instead of removing files automatically.
        if (Test-Path -LiteralPath $stage) {
            $message = $_.Exception.Message + "`r`nIncomplete files were kept at: $stage"
            throw $message
        }
        throw
    }
}
