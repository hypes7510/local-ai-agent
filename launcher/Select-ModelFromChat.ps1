param(
    [Parameter(Mandatory=$true)][string]$Root,
    [Parameter(Mandatory=$true)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$')][string]$ProfileId,
    [Parameter(Mandatory=$true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedConfigurationHash
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-StrictMode -Version Latest
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)

function Get-ChatSelectionSnapshot {
    param([string]$Installation)
    $configFile = Join-Path $Installation 'config.json'
    if ((Get-Item -LiteralPath $configFile).Length -gt 2MB) { throw 'The model settings file is too large.' }
    $bytes = [IO.File]::ReadAllBytes($configFile)
    if ($bytes.Length -gt 2MB) { throw 'The model settings file is too large.' }
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $digest = [BitConverter]::ToString($hash.ComputeHash($bytes)).Replace('-','').ToLowerInvariant() }
    finally { $hash.Dispose() }
    $config = ([Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xfeff)) | ConvertFrom-Json
    $selectedId = ''
    if ($config.PSObject.Properties.Name -contains 'profileId') { $selectedId = [string]$config.profileId }
    if (-not $selectedId) {
        $matching = @(Get-LocalAIModelProfiles -Root $Installation | Where-Object { $_.ModelPath -ieq $config.modelPath })
        if ($matching.Count -eq 1) { $selectedId = [string]$matching[0].Id }
    }
    [pscustomobject][ordered]@{
        ProfileId=$selectedId;ModelAlias=[string]$config.modelName;ModelPath=[string]$config.modelPath
        ContextLength=[int]$config.contextLength;ConfigurationHash=$digest
    }
}

try {
    $rootPath = (Get-Item -LiteralPath $Root -Force).FullName
    foreach ($path in @($rootPath,(Join-Path $rootPath 'Profiles'),(Join-Path $rootPath 'Models'),(Join-Path $rootPath 'config.json'))) {
        $cursor = [IO.Path]::GetFullPath($path)
        if ($cursor.StartsWith('\\')) { throw 'Use a local model library.' }
        while ($cursor) {
            if ((Test-Path -LiteralPath $cursor) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'The model library must not contain reparse points.'
            }
            $parent = Split-Path -Parent $cursor
            if ($parent -eq $cursor) { break }
            $cursor = $parent
        }
    }
    . (Join-Path $rootPath 'ModelLibrary.ps1')
    if (-not (Get-Command Set-LocalAIModelProfile).Parameters.ContainsKey('ExpectedConfigurationHash')) {
        throw 'The model library needs guarded profile selection support before chat can select models.'
    }
    $before = Get-ChatSelectionSnapshot -Installation $rootPath
    if ($before.ConfigurationHash -ine $ExpectedConfigurationHash) { throw 'The selected model settings changed. Refresh the model list and try again.' }
    $profilePath = Join-Path (Join-Path $rootPath 'Profiles') ($ProfileId + '.json')
    $profileFile = Get-Item -LiteralPath $profilePath -Force
    if ($profileFile.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The selected model profile must not be a reparse point.'
    }
    if ($profileFile.Length -gt 2MB) { throw 'The selected model profile is too large.' }
    $requestedProfile = Get-Content -LiteralPath $profilePath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($requestedProfile.SchemaVersion -ne 1 -or [string]$requestedProfile.Id -cne $ProfileId -or -not $requestedProfile.Settings) {
        throw 'The selected profile identity does not match its registered filename.'
    }
    $profile = Set-LocalAIModelProfile -Root $rootPath -ProfilePath $profilePath -ExpectedConfigurationHash $ExpectedConfigurationHash
    $after = Get-ChatSelectionSnapshot -Installation $rootPath
    if ($after.ProfileId -cne [string]$profile.Id -or $after.ModelPath -ine [string]$profile.ModelPath) {
        throw 'Another model selection superseded this change. Refresh the model list before continuing.'
    }
    [Console]::WriteLine('LOCALAI_MODEL_CHANGE ' + ([pscustomobject]@{
        Previous=$before;Current=$after;Changed=($before.ConfigurationHash -cne $after.ConfigurationHash)
    } | ConvertTo-Json -Depth 5 -Compress))
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
