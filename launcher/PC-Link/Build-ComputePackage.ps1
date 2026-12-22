param(
    [string]$InstallRoot = 'A:\LocalAI',
    [Parameter(Mandatory=$true)][string]$DesktopAddress,
    [string]$OutputDirectory = 'A:\LocalAI\Installers\Second PC'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$config = Get-Content -LiteralPath (Join-Path $InstallRoot 'config.json') -Raw | ConvertFrom-Json
$runtime = [IO.Path]::GetDirectoryName([string]$config.serverPath)
$model = Join-Path $InstallRoot 'Models\Status\Qwen3-4B-Instruct-2507-Q4_K_M.gguf'
$expected = '8CDB57CBB880D313736A9BC4E3D3D2485F145B5E19CF33783746E753E82641FC'
if ((Get-FileHash -LiteralPath $model).Hash -ne $expected) { throw 'The installed model checksum does not match the package manifest.' }
$output = (New-Item -Path $OutputDirectory -ItemType Directory -Force).FullName
$zipName = 'Local AI Compute Host v25.zip'
$final = Join-Path $output $zipName
if (Test-Path -LiteralPath $final) { throw 'A package with this version already exists. Move it aside if you want to rebuild it.' }
$workspace = (New-Item -Path (Join-Path $output ('package-' + [Guid]::NewGuid().ToString('N'))) -ItemType Directory).FullName
$partial = Join-Path $workspace $zipName
$worker = Join-Path $workspace 'Local AI Compute Host.exe'
$csc = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /platform:x64 /optimize /r:System.Security.dll "/out:$worker" (Join-Path $PSScriptRoot 'Worker.cs') (Join-Path $PSScriptRoot '..\Chat\ComputeRelay.cs')
if ($LASTEXITCODE) { throw 'The Compute Host build failed.' }
$zip = [IO.Compression.ZipFile]::Open($partial, [IO.Compression.ZipArchiveMode]::Create)
try {
    function Add-Entry([string]$Source, [string]$Name) {
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $Source, $Name, [IO.Compression.CompressionLevel]::NoCompression)
    }
    foreach ($name in @('Start-ComputeHost.ps1','Start Compute Host.cmd','Start Compute Host - CPU.cmd','Read me.txt')) {
        Add-Entry (Join-Path $PSScriptRoot $name) $name
    }
    Add-Entry $worker 'Local AI Compute Host.exe'
    $addressFile = Join-Path $workspace 'desktop-address.txt'
    [IO.File]::WriteAllText($addressFile, $DesktopAddress)
    Add-Entry $addressFile 'desktop-address.txt'
    Add-Entry $model ('models/' + [IO.Path]::GetFileName($model))
    $runtimeFiles = Get-ChildItem -LiteralPath $runtime -File | Where-Object {$_.Extension -eq '.dll' -or $_.Name -eq 'llama-server.exe' -or $_.Name -like '*LICENSE*'}
    foreach ($file in $runtimeFiles) { Add-Entry $file.FullName ('runtime/' + $file.Name) }
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $runtime 'cuda_v12') -File -Filter '*.dll')) {
        Add-Entry $file.FullName ('runtime/cuda_v12/' + $file.Name)
    }
} finally { $zip.Dispose() }
Move-Item -LiteralPath $partial -Destination $final
$sha = (Get-FileHash -LiteralPath $final).Hash
[IO.File]::WriteAllText($final+'.sha256', $sha)
foreach ($name in @('SendComputeInstaller.py','Send Compute Installer.cmd','Read me.txt')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination (Join-Path $output $name)
}
Remove-Item -LiteralPath $addressFile,$worker
Remove-Item -LiteralPath $workspace
[pscustomobject]@{Installer=$final; Sha256=$sha; Bytes=(Get-Item -LiteralPath $final).Length}
