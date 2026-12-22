param([string]$DesktopAddress = '', [string]$HostAddress = '', [switch]$CpuOnly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Test-PrivateIp([string]$Text) {
    $ip = $null
    if (-not [Net.IPAddress]::TryParse($Text, [ref]$ip) -or $ip.AddressFamily -ne 'InterNetwork' -or $ip.ToString() -cne $Text) { return $false }
    $a = $ip.GetAddressBytes()
    return $a[0] -eq 10 -or ($a[0] -eq 192 -and $a[1] -eq 168) -or ($a[0] -eq 172 -and $a[1] -ge 16 -and $a[1] -le 31)
}

$model = $null
try {
    $addresses = @(Get-NetIPAddress -AddressFamily IPv4 |
        Where-Object { Test-PrivateIp ([string]$_.IPAddress) } | Sort-Object IPAddress -Unique)
    if (-not $addresses.Count) { throw 'Connect this PC to the home network first.' }
    if (-not $HostAddress) {
        if ($addresses.Count -eq 1) { $HostAddress = $addresses[0].IPAddress }
        else {
            $addresses | Format-Table InterfaceAlias,IPAddress | Out-Host
            $HostAddress = Read-Host 'Enter this model PC home network address'
        }
    }
    if (-not ($HostAddress -in $addresses.IPAddress)) { throw 'Choose an IPv4 address assigned to this PC.' }
    if (-not $DesktopAddress) {
        $hint = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'desktop-address.txt') -Raw).Trim()
        $answer = Read-Host "Main PC IPv4 address [Enter for $hint]"
        $DesktopAddress = if ($answer) { $answer.Trim() } else { $hint }
    }
    if (-not (Test-PrivateIp $DesktopAddress)) { throw 'Use the main PC numeric private IPv4 address.' }
    if ($HostAddress -eq $DesktopAddress) { throw 'The main PC and compute PC need different IP addresses.' }

    $certificatePath = Join-Path $PSScriptRoot 'compute-host-cert.txt'
    $cert = $null
    if (Test-Path -LiteralPath $certificatePath) {
        $thumb = (Get-Content -LiteralPath $certificatePath -Raw).Trim()
        if ($thumb -match '^[A-Fa-f0-9]{40}$') {
            $cert = Get-Item -LiteralPath ('Cert:\CurrentUser\My\' + $thumb) -ErrorAction SilentlyContinue
            if ($cert -and ($cert.NotAfter -lt (Get-Date).AddDays(7) -or -not $cert.HasPrivateKey)) { $cert = $null }
        }
    }
    if (-not $cert) {
        $certArgs = @{DnsName='LocalAI-Compute'; CertStoreLocation='Cert:\CurrentUser\My'; KeyAlgorithm='RSA'
            KeyLength=2048; HashAlgorithm='SHA256'; NotAfter=(Get-Date).AddYears(2)}
        $cert = New-SelfSignedCertificate @certArgs
        [IO.File]::WriteAllText($certificatePath, $cert.Thumbprint)
    }

    $runtime = Join-Path $PSScriptRoot 'runtime'
    $exe = Join-Path $runtime 'llama-server.exe'
    $weights = Join-Path $PSScriptRoot 'models\Qwen3-4B-Instruct-2507-Q4_K_M.gguf'
    if (-not (Test-Path -LiteralPath $weights -PathType Leaf)) { throw 'Extract the entire installer ZIP before opening Compute Host.' }
    $port = 11439
    if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) { throw 'Compute Host is already running or port 11439 is occupied.' }
    $logs = Join-Path $PSScriptRoot 'logs'
    New-Item -ItemType Directory -Path $logs -Force | Out-Null
    $env:PATH = $runtime + ';' + (Join-Path $runtime 'cuda_v12') + ';' + [Environment]::SystemDirectory
    Get-ChildItem Env: | Where-Object { $_.Name -match '^(LLAMA_|GGML_|CUDA_VISIBLE_DEVICES$)' } |
        ForEach-Object { Remove-Item -LiteralPath ('Env:' + $_.Name) }
    $device = @('--device','none','--n-gpu-layers','0','--no-kv-offload','--no-op-offload')
    if (-not $CpuOnly) {
        $env:GGML_BACKEND_PATH = Join-Path $runtime 'cuda_v12\ggml-cuda.dll'
        $old = $ErrorActionPreference
        try {
            $ErrorActionPreference = 'Continue'
            $detected = (& $exe --list-devices 2>&1 | ForEach-Object { [string]$_ }) -join "\n"
        } finally { $ErrorActionPreference = $old }
        if ($detected -match '(?m)^\s*(CUDA[0-9]+):') {
            $device = @('--device',$Matches[1],'--split-mode','none','--n-gpu-layers','auto','--fit','on','--fit-target','896')
            Write-Host "Using $($Matches[1]) with VRAM-aware offload."
        } else {
            Remove-Item Env:\GGML_BACKEND_PATH -ErrorAction SilentlyContinue
            Write-Host 'CUDA is unavailable. Starting on the CPU.' -ForegroundColor Yellow
        }
    }
    $arguments = @('--model',('"' + $weights + '"'),'--alias','qwen3-4b-worker','--host','127.0.0.1','--port',"$port",
        '--ctx-size','32768','--parallel','1','--threads','8','--threads-batch','12','--cache-type-k','q8_0',
        '--cache-type-v','q8_0','--flash-attn','on','--reasoning','off','--reasoning-budget','0',
        '--no-webui','--no-webui-mcp-proxy','--slots','--no-warmup','--timeout','360') + $device
    $startArgs = @{FilePath=$exe;ArgumentList=$arguments;WorkingDirectory=$runtime;WindowStyle='Hidden';PassThru=$true
        RedirectStandardOutput=(Join-Path $logs 'model.out.log');RedirectStandardError=(Join-Path $logs 'model.err.log')}
    $model = Start-Process @startArgs
    Write-Host 'Loading Qwen3 4B...'
    $ready = $false
    $deadline = (Get-Date).AddMinutes(3)
    while (-not $ready -and (Get-Date) -lt $deadline) {
        if ($model.HasExited) { throw 'The model process stopped. See logs\model.err.log. Try the CPU launcher if CUDA could not start.' }
        try { $ready = (Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 2).status -eq 'ok' }
        catch { Start-Sleep -Milliseconds 700 }
    }
    $owned = @(Get-NetTCPConnection -LocalPort $port -State Listen |
        Where-Object OwningProcess -eq $model.Id)
    if (-not $ready -or -not $owned.Count) { throw 'Compute Host could not verify its local model.' }
    Write-Host "Compute uses TCP 11438 at $HostAddress. Incoming connections are restricted to $DesktopAddress."
    & (Join-Path $PSScriptRoot 'Local AI Compute Host.exe') $HostAddress $DesktopAddress $port $cert.Thumbprint
    if ($LASTEXITCODE) { throw 'The private compute listener stopped.' }
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
} finally {
    if ($model -and -not $model.HasExited) { Stop-Process -InputObject $model -ErrorAction SilentlyContinue }
}
