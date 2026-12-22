param(
    [Parameter(Mandatory=$true)][string]$BuildPath,
    [string]$InstallRoot = 'A:\LocalAI'
)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $InstallRoot).FullName
if (-not (Test-Path -LiteralPath (Join-Path $root 'config.json') -PathType Leaf)) {
    throw 'Choose the existing Local AI installation folder.'
}
$build = Get-Item -LiteralPath $BuildPath
$info = [Diagnostics.FileVersionInfo]::GetVersionInfo($build.FullName)
if ($build.PSIsContainer -or $build.Extension -ine '.exe' -or $info.ProductName -cne 'Local AI Agent' -or $info.FileMajorPart -lt 3) {
    throw 'Choose a built Local AI Agent executable with a version of 3 or higher.'
}

$destination = Join-Path $root ('Local AI Agent v' + $info.FileMajorPart + '.exe')
$checksumFile = $destination + '.sha256'
$checksum = (Get-FileHash -LiteralPath $build.FullName -Algorithm SHA256).Hash
if (Test-Path -LiteralPath $destination) {
    if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $checksum) {
        throw 'That version is already installed. Increment the version before publishing another build.'
    }
} else {
    $staged = $destination + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        Copy-Item -LiteralPath $build.FullName -Destination $staged
        if ((Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash -ne $checksum) { throw 'The staged update copy did not match the original.' }
        Move-Item -LiteralPath $staged -Destination $destination
    } finally { if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged -Force } }
}
if (-not (Test-Path -LiteralPath $checksumFile) -or [IO.File]::ReadAllText($checksumFile).Trim() -ne $checksum) {
    $stagedChecksum = $checksumFile + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($stagedChecksum, $checksum, [Text.Encoding]::ASCII)
        if (Test-Path -LiteralPath $checksumFile) { [IO.File]::Replace($stagedChecksum, $checksumFile, $null) }
        else { Move-Item -LiteralPath $stagedChecksum -Destination $checksumFile }
    } finally { if (Test-Path -LiteralPath $stagedChecksum) { Remove-Item -LiteralPath $stagedChecksum -Force } }
}
[pscustomobject]@{ Installed = $destination; Version = $info.FileMajorPart; SHA256 = $checksum }
