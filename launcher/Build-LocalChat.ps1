param([Parameter(Mandatory = $true)][string]$OutputPath)

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$speechRoot = Join-Path $env:windir 'Microsoft.NET\assembly\GAC_MSIL\System.Speech'
$speech = Get-ChildItem -LiteralPath $speechRoot -Recurse -Filter System.Speech.dll |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $speech) { throw 'System.Speech for .NET Framework is unavailable.' }

$chat = Join-Path $PSScriptRoot 'Chat'
$icon = Join-Path $chat 'LocalAI.ico'
$phonePage = Join-Path $PSScriptRoot 'web\phone-chat.html'
$sources = @(Get-ChildItem -LiteralPath $chat -Filter '*.cs' | Select-Object -ExpandProperty FullName)
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
& $compiler /nologo /target:winexe /platform:x64 /optimize+ "/out:$output" "/win32icon:$icon" `
    "/resource:$phonePage,LocalAI.PhoneChat.html" /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
    /reference:System.Web.Extensions.dll /reference:System.Security.dll /reference:System.IO.Compression.dll "/reference:$speech" $sources
if ($LASTEXITCODE -ne 0) { throw "Local AI Agent build failed ($LASTEXITCODE)." }
Get-Item -LiteralPath $output
