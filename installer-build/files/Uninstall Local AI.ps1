# Removes only what Local AI installed or created. Never deletes the install folder wholesale.
param([ValidateSet('Ask', 'All', 'KeepData')][string]$Mode = 'Ask')

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$root = $PSScriptRoot.TrimEnd('\')
$manifest = Join-Path $root 'installed-files.txt'
if (-not (Test-Path -LiteralPath $manifest)) {
    if ($Mode -eq 'Ask') { [Windows.Forms.MessageBox]::Show('installed-files.txt is missing, so nothing was removed.', 'Uninstall Local AI') | Out-Null }
    exit 1
}

$quiet = $Mode -ne 'Ask'
if (-not $quiet) {
    $answer = [Windows.Forms.MessageBox]::Show(
        "Remove Local AI Agent from:`n$root`n`nYes = also delete imported models, chats and work files.`nNo = keep Models, Profiles, Work and chats.`nCancel = do nothing.",
        'Uninstall Local AI', 'YesNoCancel', 'Question', 'Button2')
    if ($answer -eq 'Cancel') { exit 0 }
    $Mode = if ($answer -eq 'Yes') { 'All' } else { 'KeepData' }
}

try { & (Join-Path $root 'Stop-LocalAI.ps1') -NoDialogs } catch { }
Get-Process -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800

$list = Join-Path $root 'installed-shortcuts.txt'
if (Test-Path -LiteralPath $list) {
    $shell = New-Object -ComObject WScript.Shell
    foreach ($path in Get-Content -LiteralPath $list -Encoding UTF8) {
        if (-not $path -or -not (Test-Path -LiteralPath $path)) { continue }
        # Leave a shortcut alone if it has since been pointed somewhere else.
        $link = $shell.CreateShortcut($path)
        if ("$($link.TargetPath) $($link.Arguments)".IndexOf($root + '\', [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            Remove-Item -LiteralPath $path -Force
        }
    }
}
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Local AI Agent'
if ((Test-Path -LiteralPath $menu) -and -not (Get-ChildItem -LiteralPath $menu -Force)) { Remove-Item -LiteralPath $menu -Force }

$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\LocalAIAgent'
if ((Test-Path $key) -and (Get-ItemProperty $key).InstallLocation -ieq $root) { Remove-Item $key -Recurse -Force }

foreach ($rel in Get-Content -LiteralPath $manifest -Encoding UTF8) {
    if (-not $rel) { continue }
    $path = [IO.Path]::GetFullPath((Join-Path $root $rel))
    if ($path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) -and $path -ine $PSCommandPath) {
        Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    }
}
foreach ($name in 'config.json', 'installed-shortcuts.txt', 'logs', 'run') {
    $path = Join-Path $root $name
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue }
}
if ($Mode -eq 'All') {
    foreach ($name in 'Models', 'Profiles', 'Work', 'ClaudeCode', 'Settings') {
        $path = Join-Path $root $name
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
# An empty manifest marks a kept data folder so Setup can reinstall into it.
if ($Mode -eq 'KeepData') { [IO.File]::WriteAllText($manifest, '') } else { Remove-Item -LiteralPath $manifest -Force -ErrorAction SilentlyContinue }

# Remove folders only when they are empty, deepest first.
Get-ChildItem -LiteralPath $root -Recurse -Directory -Force | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
    if (-not (Get-ChildItem -LiteralPath $_.FullName -Force)) { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
}
Set-Location $env:TEMP
if (-not (Get-ChildItem -LiteralPath $root -Force)) { Remove-Item -LiteralPath $root -Force -ErrorAction SilentlyContinue }
if (-not $quiet) { [Windows.Forms.MessageBox]::Show('Local AI Agent was removed.', 'Uninstall Local AI') | Out-Null }
