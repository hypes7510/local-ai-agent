param(
    [switch]$Small,
    [string]$Installed = 'A:\LocalAI',
    [string]$Source = (Join-Path (Split-Path -Parent $PSScriptRoot) 'launcher'),
    [string]$Runtime = 'X:\LocalAI\Ollama\lib\ollama'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

$build = $PSScriptRoot
$stage = Join-Path $build 'stage'
$out = Join-Path $build 'output'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage, $out | Out-Null

# App
Copy-Item (Join-Path $Installed 'Local AI Agent v33.exe') $stage
Copy-Item (Join-Path $Installed 'Local AI Agent v33.exe.sha256') $stage
# Scripts and readmes from the project source (newest), excluding dev-only tools and the personal config
$skip = @('config.json', 'Build-LocalChat.ps1', 'Stage-ChatUpdate.ps1')
Get-ChildItem $Source -File | Where-Object { $skip -notcontains $_.Name } | Copy-Item -Destination $stage
Copy-Item (Join-Path $Installed 'Templates') (Join-Path $stage 'Templates') -Recurse
New-Item -ItemType Directory -Force (Join-Path $stage 'web') | Out-Null
Copy-Item (Join-Path $Source 'web\index.html') (Join-Path $stage 'web')
if (-not $Small) {
Copy-Item (Join-Path $Installed 'Speech') (Join-Path $stage 'Speech') -Recurse
# Model runtime: root binaries + CUDA 13 backend (what Start-LocalAI.ps1 requires)
$rt = Join-Path $stage 'Runtime\llama'
New-Item -ItemType Directory -Force $rt | Out-Null
Get-ChildItem $Runtime -File | Copy-Item -Destination $rt
Copy-Item (Join-Path $Runtime 'cuda_v13') (Join-Path $rt 'cuda_v13') -Recurse
}
# Installer extras
Get-ChildItem (Join-Path $build 'files') -File | Copy-Item -Destination $stage
$notes = if ($Small) { 'small.txt' } else { 'full.txt' }
Copy-Item (Join-Path $build "notes\$notes") (Join-Path $stage 'INSTALL NOTES.txt')
# The readme describes this PC; make the shipped copy generic
$readme = Join-Path $stage 'Read me.txt'
$text = [IO.File]::ReadAllText($readme)
$text = $text.Replace('A:\LocalAI\Models', 'the Models folder') -replace ',\s+including\s+the tested 80B model', ''
[IO.File]::WriteAllText($readme, $text)

# Fresh imports get the settings the chat needs (hand-tuned on this PC). Without them the first message fails.
$library = Join-Path $stage 'ModelLibrary.ps1'
$text = [IO.File]::ReadAllText($library)
$call = '$settings = New-LocalAIModelSettings -Info $info -BaseConfig $base'
if (($text.Split([string[]]@($call), 'None').Count - 1) -ne 1) { throw 'ModelLibrary.ps1 changed; review the importer defaults patch.' }
$defaults = @"
$call
    `$settings.contextLength = 32768
    `$settings.flashAttention = 'on'
    `$settings.cacheTypeK = 'q8_0'
    `$settings.cacheTypeV = 'q8_0'
    `$settings.compactChatPrompt = `$true
    `$settings.chatMaxOutputTokens = 4096
    if (`$info.Architecture -eq 'qwen35') {
        `$settings.reasoningMode = 'off'
        `$settings.chatTemplateFile = 'qwen-local-chat-1888fd6ffa4bf55d.jinja'
    }
"@
[IO.File]::WriteAllText($library, $text.Replace($call, $defaults))

# Verify the app copy
$expected = (Get-Content (Join-Path $stage 'Local AI Agent v33.exe.sha256') -Raw).Trim()
if ((Get-FileHash (Join-Path $stage 'Local AI Agent v33.exe')).Hash -ne $expected) { throw 'Staged app hash mismatch.' }

# Zip payload
$zip = Join-Path $build 'payload.zip'
if (Test-Path $zip) { Remove-Item $zip -Force }
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

# Compile setup stub
$csc = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$stub = Join-Path $build 'SetupStub.exe'
$icon = Join-Path $Source 'Chat\LocalAI.ico'
$define = if ($Small) { '/define:SMALL' } else { '/define:FULL' }
& $csc /nologo $define /target:winexe /platform:x64 /optimize+ "/out:$stub" "/win32icon:$icon" `
    /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.IO.Compression.dll `
    /reference:Microsoft.CSharp.dll /reference:System.Core.dll (Join-Path $build 'Setup.cs')
if ($LASTEXITCODE -ne 0) { throw "Setup build failed ($LASTEXITCODE)." }

# Stub + zip + [offset int64][magic]
$name = if ($Small) { 'LocalAIAgent-v33-Small-Setup.exe' } else { 'LocalAIAgent-v33-Setup.exe' }
$setup = Join-Path $out $name
$fs = [IO.File]::Create($setup)
try {
    $s = [IO.File]::OpenRead($stub); $s.CopyTo($fs); $s.Dispose()
    $offset = $fs.Position
    $z = [IO.File]::OpenRead($zip); $z.CopyTo($fs, 4MB); $z.Dispose()
    $fs.Write([BitConverter]::GetBytes([int64]$offset), 0, 8)
    $magic = [Text.Encoding]::ASCII.GetBytes('LAIPKG01'); $fs.Write($magic, 0, 8)
} finally { $fs.Dispose() }

$hash = (Get-FileHash $setup).Hash
Set-Content -LiteralPath ($setup + '.sha256.txt') -Value $hash -Encoding ascii
$stageSize = (Get-ChildItem $stage -Recurse -File | Measure-Object Length -Sum).Sum
[pscustomobject]@{ Setup = $setup; SizeMB = [math]::Round((Get-Item $setup).Length / 1MB, 1); UncompressedMB = [math]::Round($stageSize / 1MB, 1); SHA256 = $hash }
