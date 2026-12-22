# Exact-file removal of registered models after a replacement is running.
# Compatible with Windows PowerShell 5.1. Merely dot-sourcing this file deletes nothing.

function Get-LocalAIRemovalRoot {
    param([string]$Root)
    $item = Get-Item -LiteralPath $Root -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or $null -eq $item.Parent -or $item.PSProvider.Name -ne 'FileSystem' -or
        ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The Local AI installation must be an ordinary filesystem directory.'
    }
    $rootPath = $item.FullName.TrimEnd('\')
    $ancestor = $item
    while ($null -ne $ancestor) {
        if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'A Local AI parent directory is a reparse point.' }
        $ancestor = $ancestor.Parent
    }
    return $rootPath
}

function Assert-LocalAIRemovalPath {
    param([string]$Root, [string]$Path, [ValidateSet('Models','Profiles')][string]$Area)
    if (-not [IO.Path]::IsPathRooted($Path)) { throw 'Model removal requires absolute paths.' }
    $full = [IO.Path]::GetFullPath($Path)
    $areaRoot = [IO.Path]::GetFullPath((Join-Path $Root $Area)).TrimEnd('\')
    if (-not $full.StartsWith($areaRoot + '\', [StringComparison]::OrdinalIgnoreCase) -or
        $full.Substring([IO.Path]::GetPathRoot($full).Length).Contains(':')) {
        throw "A removal path is outside the registered $Area directory: $Path"
    }
    if ($Area -eq 'Profiles' -and
        ([IO.Path]::GetDirectoryName($full) -ine $areaRoot -or [IO.Path]::GetExtension($full) -ine '.json')) {
        throw 'Only model profile JSON files directly inside Profiles may be removed.'
    }
    $leaf = Get-Item -LiteralPath $full -Force -ErrorAction Stop
    if ($leaf.PSIsContainer) { throw 'Model removal never deletes directories.' }
    $ancestorPath = $full
    while ($ancestorPath.Length -gt $Root.Length) {
        $ancestor = Get-Item -LiteralPath $ancestorPath -Force -ErrorAction Stop
        if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "A removal path traverses a reparse point: $ancestorPath"
        }
        $ancestorPath = [IO.Path]::GetDirectoryName($ancestorPath)
    }
    return $leaf.FullName
}

function Get-LocalAIRemovalHardLinks {
    param([string]$Root, [string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.PSObject.Properties.Name -notcontains 'LinkType' -or $item.LinkType -ne 'HardLink') { return }
    $targets = @()
    if ($item.PSObject.Properties.Name -contains 'Target') {
        $targets = @($item.Target | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
    }
    if ($targets.Count -eq 0) {
        $fsutil = Get-Command fsutil.exe -ErrorAction Stop
        $listing = @(& $fsutil.Source hardlink list $item.FullName 2>&1)
        if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate model hard links safely. No models were removed.' }
        $volumeRoot = [IO.Path]::GetPathRoot($item.FullName)
        $targets = @($listing | ForEach-Object {
            $line = ([string]$_).Trim()
            if ($line.StartsWith('\') -and -not $line.StartsWith('\\')) {
                Join-Path $volumeRoot $line.TrimStart('\')
            }
        })
        if ($targets.Count -eq 0) { throw 'The model hard link listing was not recognized.' }
    }
    $identity = Get-LocalAIRemovalFileIdentity $item.FullName
    $prefix = (Join-Path $Root 'Models').TrimEnd('\') + '\'
    foreach ($target in $targets) {
        if ([string]::IsNullOrWhiteSpace([string]$target)) { continue }
        $targetPath = [string]$target
        if (-not [IO.Path]::IsPathRooted($targetPath)) { $targetPath = Join-Path $item.DirectoryName $targetPath }
        $targetPath = [IO.Path]::GetFullPath($targetPath)
        # Hard links outside this installation are never followed or removed.
        if ($targetPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            $validated = Assert-LocalAIRemovalPath -Root $Root -Path $targetPath -Area Models
            if ((Get-LocalAIRemovalFileIdentity $validated) -cne $identity) { throw 'A model hard link target changed during inspection.' }
            $validated
        }
    }
}

function Get-LocalAIRemovalFileIdentity {
    param([string]$Path)
    if (-not ('LocalAI.RemovalFileIdentityV1' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace LocalAI {
    public static class RemovalFileIdentityV1 {
        [StructLayout(LayoutKind.Sequential)] private struct Info {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);
        public static string Read(string path) {
            using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                Info info;
                if (!GetFileInformationByHandle(file.SafeFileHandle, out info))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                return String.Format("{0:X8}:{1:X8}:{2:X8}", info.Volume, info.IndexHigh, info.IndexLow);
            }
        }
    }
}
'@
    }
    [LocalAI.RemovalFileIdentityV1]::Read($Path)
}

function Get-LocalAIRemovalManifests {
    param([string]$Root, [object]$ModelPaths)
    $digests = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($path in $ModelPaths) {
        if ([IO.Path]::GetFileName([string]$path) -match '^sha256-([a-fA-F0-9]{64})$') { $null = $digests.Add('sha256:' + $Matches[1]) }
    }
    if ($digests.Count -eq 0) { return }
    $directories = New-Object 'System.Collections.Generic.Stack[string]'
    foreach ($name in @('manifests','manifests-v2')) {
        $path = Join-Path (Join-Path $Root 'Models') $name
        if (Test-Path -LiteralPath $path -PathType Container) { $directories.Push($path) }
    }
    $seen = 0
    while ($directories.Count -gt 0) {
        $directory = Get-Item -LiteralPath $directories.Pop() -Force -ErrorAction Stop
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Ollama manifest directories must not be reparse points.' }
        foreach ($entry in @(Get-ChildItem -LiteralPath $directory.FullName -Force -ErrorAction Stop)) {
            $seen++
            if ($seen -gt 10000) { throw 'The local manifest directory exceeds the cleanup inspection limit.' }
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Ollama manifest paths must not be reparse points.' }
            if ($entry.PSIsContainer) { $directories.Push($entry.FullName); continue }
            if ($entry.Length -gt 1MB) { continue }
            try { $manifest = Get-Content -LiteralPath $entry.FullName -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop }
            catch { continue }
            if ($null -eq $manifest -or $manifest.PSObject.Properties.Name -notcontains 'layers') { continue }
            $weights = @($manifest.layers | Where-Object {
                $_.PSObject.Properties.Name -contains 'mediaType' -and $_.mediaType -eq 'application/vnd.ollama.image.model'
            })
            if ($weights.Count -eq 0) { continue }
            $allRemoved = $true
            foreach ($weight in $weights) {
                if ($weight.PSObject.Properties.Name -notcontains 'digest' -or -not $digests.Contains([string]$weight.digest)) { $allRemoved = $false }
            }
            if ($allRemoved) { Assert-LocalAIRemovalPath -Root $Root -Path $entry.FullName -Area Models }
        }
    }
}

function Get-LocalAIModelRemovalPlan {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][string]$Root, [Parameter(Mandatory=$true)][string]$KeepProfilePath)
    $rootPath = Get-LocalAIRemovalRoot $Root
    $keepPath = Assert-LocalAIRemovalPath -Root $rootPath -Path $KeepProfilePath -Area Profiles
    $profilesDirectory = Join-Path $rootPath 'Profiles'
    $profiles = New-Object 'System.Collections.Generic.List[object]'
    $ids = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in @(Get-ChildItem -LiteralPath $profilesDirectory -Filter '*.json' -File -Force -ErrorAction Stop)) {
        $profilePath = Assert-LocalAIRemovalPath -Root $rootPath -Path $file.FullName -Area Profiles
        try { $profile = Get-Content -LiteralPath $profilePath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop }
        catch { throw "A model profile is unreadable; nothing will be removed: $profilePath" }
        $required = @('SchemaVersion','Id','DisplayName','ModelPath','ModelFiles','Settings')
        foreach ($name in $required) {
            if ($profile.PSObject.Properties.Name -notcontains $name) { throw "Malformed model profile: $profilePath" }
        }
        if ($profile.SchemaVersion -ne 1 -or [string]$profile.Id -notmatch '^[a-zA-Z0-9_-]{1,128}$' -or
            [IO.Path]::GetFileNameWithoutExtension($profilePath) -ine [string]$profile.Id -or
            -not $ids.Add([string]$profile.Id) -or $null -eq $profile.Settings -or
            $profile.Settings.PSObject.Properties.Name -notcontains 'modelName' -or
            [string]::IsNullOrWhiteSpace([string]$profile.Settings.modelName)) {
            throw "Unsupported or malformed model profile: $profilePath"
        }
        $modelPath = Assert-LocalAIRemovalPath -Root $rootPath -Path ([string]$profile.ModelPath) -Area Models
        $files = @($profile.ModelFiles)
        if ($files.Count -lt 1 -or $files.Count -gt 1024) { throw "Invalid model file list: $profilePath" }
        $registered = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        foreach ($modelFile in $files) {
            $filePath = Assert-LocalAIRemovalPath -Root $rootPath -Path ([string]$modelFile) -Area Models
            $null = $registered.Add($filePath)
        }
        if (-not $registered.Contains($modelPath)) { throw "The profile's primary model is not in its file list: $profilePath" }
        $profiles.Add([pscustomobject]@{Profile=$profile;Path=$profilePath;ModelPath=$modelPath;Files=$registered})
    }
    $keep = @($profiles | Where-Object { $_.Path -ieq $keepPath })
    if ($keep.Count -ne 1) { throw 'The replacement profile is not registered in this installation.' }
    $keep = $keep[0]
    $modelPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $profilePaths = New-Object 'System.Collections.Generic.List[string]'
    foreach ($entry in $profiles) {
        if ($entry.Path -ieq $keepPath) { continue }
        $profilePaths.Add($entry.Path)
        foreach ($modelFile in $entry.Files) {
            if (-not $keep.Files.Contains($modelFile)) { $null = $modelPaths.Add($modelFile) }
            foreach ($link in @(Get-LocalAIRemovalHardLinks -Root $rootPath -Path $modelFile)) {
                if (-not $keep.Files.Contains($link)) { $null = $modelPaths.Add($link) }
            }
        }
    }
    [pscustomobject]@{
        LibraryRoot=$rootPath; KeepProfileId=[string]$keep.Profile.Id; KeepProfilePath=$keepPath
        KeepModelPath=$keep.ModelPath; KeepModelName=[string]$keep.Profile.Settings.modelName
        ProfilePaths=[string[]]@($profilePaths | Sort-Object)
        ModelPaths=[string[]]@($modelPaths | Sort-Object)
        OwnedMetadataPaths=[string[]]@(Get-LocalAIRemovalManifests -Root $rootPath -ModelPaths $modelPaths)
    }
}

function Assert-LocalAIReplacementReady {
    param([string]$Root, [object]$Plan)
    $config = Get-Content -LiteralPath (Join-Path $Root 'config.json') -Raw -ErrorAction Stop | ConvertFrom-Json
    $saved = Get-Content -LiteralPath (Join-Path $Root 'run\server.json') -Raw -ErrorAction Stop | ConvertFrom-Json
    if ([IO.Path]::GetFullPath([string]$config.modelPath) -ine $Plan.KeepModelPath -or
        [string]$config.profileId -ine $Plan.KeepProfileId -or [string]$config.modelName -cne $Plan.KeepModelName -or
        [IO.Path]::GetFullPath([string]$saved.modelPath) -ine $Plan.KeepModelPath -or
        [IO.Path]::GetFullPath([string]$saved.serverPath) -ine [IO.Path]::GetFullPath([string]$config.serverPath)) {
        throw 'The selected and running model do not match the replacement. No old models were removed.'
    }
    $process = Get-Process -Id ([int]$saved.pid) -ErrorAction Stop
    if ($process.HasExited -or $process.Path -ine [string]$config.serverPath -or
        $process.StartTime.ToUniversalTime().ToString('o') -cne [string]$saved.startTimeUtc) {
        throw 'The running model process identity could not be verified.'
    }
    $processInfo = Get-CimInstance Win32_Process -Filter ('ProcessId = ' + $process.Id) -ErrorAction Stop
    $modelArgument = [regex]::Match([string]$processInfo.CommandLine, '(?i)(?:^|\s)"?--model"?\s+(?:"(?<quoted>[^"]+)"|(?<bare>\S+))')
    $actualModel = $modelArgument.Groups['quoted'].Value
    if (-not $actualModel) { $actualModel = $modelArgument.Groups['bare'].Value }
    if (-not $modelArgument.Success -or [IO.Path]::GetFullPath($actualModel) -ine $Plan.KeepModelPath) {
        throw 'The running process is not using the replacement model file.'
    }
    $port = [int]$config.port
    if ($port -lt 1 -or $port -gt 65535) { throw 'Invalid local model server port.' }
    $listeners = @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction Stop |
        Where-Object { $_.OwningProcess -eq $process.Id -and $_.LocalAddress -in @('127.0.0.1','::1','0.0.0.0','::') })
    if ($listeners.Count -eq 0) { throw 'The replacement model does not own the local API listener.' }
    $baseUrl = 'http://127.0.0.1:' + $port
    $health = Invoke-RestMethod -Uri ($baseUrl + '/health') -Method Get -TimeoutSec 5 -ErrorAction Stop
    if ($health.status -cne 'ok') { throw 'The replacement model is not ready yet.' }
    $models = Invoke-RestMethod -Uri ($baseUrl + '/v1/models') -Method Get -TimeoutSec 5 -ErrorAction Stop
    if (@($models.data | Where-Object { [string]$_.id -ceq $Plan.KeepModelName }).Count -eq 0) {
        throw 'The local API is not serving the replacement model.'
    }
}

function Invoke-LocalAIModelRemovalCore {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][string]$Root, [Parameter(Mandatory=$true)][object]$Plan, [switch]$ValidateOnly)
    $rootPath = Get-LocalAIRemovalRoot $Root
    foreach ($name in @('LibraryRoot','KeepProfileId','KeepProfilePath','KeepModelPath','KeepModelName','ProfilePaths','ModelPaths','OwnedMetadataPaths')) {
        if ($Plan.PSObject.Properties.Name -notcontains $name) { throw 'The model removal plan is incomplete.' }
    }
    if ([string]$Plan.LibraryRoot -ine $rootPath) { throw 'The removal plan belongs to a different installation.' }
    $fresh = Get-LocalAIModelRemovalPlan -Root $rootPath -KeepProfilePath ([string]$Plan.KeepProfilePath)
    foreach ($name in @('KeepProfileId','KeepModelPath','KeepModelName')) {
        if ([string]$Plan.$name -cne [string]$fresh.$name) { throw 'The replacement profile changed. Create a new removal plan.' }
    }
    foreach ($name in @('ProfilePaths','ModelPaths','OwnedMetadataPaths')) {
        $old = @($Plan.$name | ForEach-Object { [string]$_ } | Sort-Object)
        $current = @($fresh.$name | ForEach-Object { [string]$_ } | Sort-Object)
        if ($old.Count -ne $current.Count -or ($old.Count -gt 0 -and @(Compare-Object $old $current -CaseSensitive).Count -ne 0)) {
            throw 'The model library changed. Create a new removal plan before removing anything.'
        }
    }
    Assert-LocalAIReplacementReady -Root $rootPath -Plan $fresh
    if ($ValidateOnly) { return $fresh }
    $removed = New-Object 'System.Collections.Generic.List[string]'
    foreach ($modelFile in $fresh.ModelPaths) {
        $literalPath = Assert-LocalAIRemovalPath -Root $rootPath -Path $modelFile -Area Models
        Remove-Item -LiteralPath $literalPath -Force -ErrorAction Stop
        $removed.Add($literalPath)
    }
    foreach ($profileFile in $fresh.ProfilePaths) {
        $literalPath = Assert-LocalAIRemovalPath -Root $rootPath -Path $profileFile -Area Profiles
        Remove-Item -LiteralPath $literalPath -Force -ErrorAction Stop
        $removed.Add($literalPath)
    }
    foreach ($metadataFile in $fresh.OwnedMetadataPaths) {
        $literalPath = Assert-LocalAIRemovalPath -Root $rootPath -Path $metadataFile -Area Models
        Remove-Item -LiteralPath $literalPath -Force -ErrorAction Stop
        $removed.Add($literalPath)
    }
    [pscustomobject]@{KeepProfileId=$fresh.KeepProfileId;RemovedPaths=[string[]]$removed.ToArray()}
}

function Invoke-LocalAIModelRemoval {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][string]$Root, [Parameter(Mandatory=$true)][object]$Plan, [switch]$ValidateOnly, [string]$ExpectedRequestId)
    $rootPath = Get-LocalAIRemovalRoot $Root
    $runPath = Join-Path $rootPath 'run'
    if (-not (Test-Path -LiteralPath $runPath -PathType Container)) { throw 'The replacement model has no runtime state.' }
    if ((Get-Item -LiteralPath $runPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The runtime directory must not be a reparse point.' }
    $libraryLock = $null
    try {
        $lockPath = Join-Path $runPath 'library.lock'
        if ((Test-Path -LiteralPath $lockPath) -and
            ((Get-Item -LiteralPath $lockPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The library lock must not be a reparse point.'
        }
        try {
            $libraryLock = New-Object IO.FileStream($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        } catch { throw 'The model library is busy. Old models were kept; retry replacement cleanup later.' }
        if (-not [string]::IsNullOrWhiteSpace($ExpectedRequestId)) {
            $requestPath = Join-Path $runPath 'pending-replacement.json'
            $request = Get-Content -LiteralPath $requestPath -Raw -ErrorAction Stop | ConvertFrom-Json
            if ($request.RequestId -cne $ExpectedRequestId) { throw 'The replacement request was cancelled or changed. Previous models were kept.' }
        }
        Invoke-LocalAIModelRemovalCore -Root $rootPath -Plan $Plan -ValidateOnly:$ValidateOnly
    } finally {
        if ($null -ne $libraryLock) { $libraryLock.Dispose() }
    }
}
