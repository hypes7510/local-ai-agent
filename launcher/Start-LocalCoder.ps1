param([string]$Folder = '', [switch]$NoLaunch)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

try {
    $config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'config.json') -Raw | ConvertFrom-Json
    $clientPath = Join-Path $env:USERPROFILE '.local\bin\claude.exe'
    $clientConfigPath = Join-Path $PSScriptRoot 'ClaudeCode\client.json'
    $clientConfig = $null
    if (Test-Path -LiteralPath $clientConfigPath -PathType Leaf) {
        $clientConfig = Get-Content -LiteralPath $clientConfigPath -Raw | ConvertFrom-Json
        if ($clientConfig.PSObject.Properties.Name -contains 'ExecutablePath' -and
            -not [string]::IsNullOrWhiteSpace([string]$clientConfig.ExecutablePath)) {
            $clientPath = [string]$clientConfig.ExecutablePath
        }
    }
    if (-not $NoLaunch -and $null -ne $clientConfig -and
        $clientConfig.PSObject.Properties.Name -contains 'PreferredModelProfilePath' -and
        $clientConfig.PSObject.Properties.Name -contains 'PreferForModelPaths') {
        $preferredProfilePath = [string]$clientConfig.PreferredModelProfilePath
        $preferForCurrentModel = @($clientConfig.PreferForModelPaths | Where-Object {
            [string]$_ -ieq [string]$config.modelPath
        }).Count -gt 0
        if ($preferForCurrentModel -and -not [string]::IsNullOrWhiteSpace($preferredProfilePath) -and
            (Test-Path -LiteralPath $preferredProfilePath -PathType Leaf)) {
            . (Join-Path $PSScriptRoot 'ModelLibrary.ps1')
            $null = Set-LocalAIModelProfile -Root $PSScriptRoot -ProfilePath $preferredProfilePath
            $config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'config.json') -Raw | ConvertFrom-Json
        }
    }
    $port = [int]$config.port
    if ($port -lt 1 -or $port -gt 65535) { throw 'The local model port is invalid.' }
    $alias = [string]$config.modelName
    if ([string]::IsNullOrWhiteSpace($alias)) { throw 'No local model is selected.' }
    $baseUrl = 'http://127.0.0.1:' + $port
    $profileDirectory = Join-Path $PSScriptRoot 'ClaudeCode\profile'
    $defaultFolder = Join-Path $PSScriptRoot 'Work'
    $processEnvironment = [ordered]@{
        ANTHROPIC_BASE_URL = $baseUrl
        ANTHROPIC_AUTH_TOKEN = 'local'
        ANTHROPIC_MODEL = $alias
        ANTHROPIC_DEFAULT_HAIKU_MODEL = $alias
        ANTHROPIC_DEFAULT_SONNET_MODEL = $alias
        ANTHROPIC_DEFAULT_OPUS_MODEL = $alias
        ANTHROPIC_DEFAULT_FABLE_MODEL = $alias
        ANTHROPIC_SMALL_FAST_MODEL = $alias
        CLAUDE_CODE_SUBAGENT_MODEL = $alias
        CLAUDE_CONFIG_DIR = $profileDirectory
        MAX_THINKING_TOKENS = '4096'
        API_TIMEOUT_MS = '1200000'
        CLAUDE_CODE_MAX_OUTPUT_TOKENS = '8192'
        CLAUDE_CODE_MAX_CONTEXT_TOKENS = [string][int]$config.contextLength
        CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC = '1'
        CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL = '1'
        CLAUDE_CODE_USE_POWERSHELL_TOOL = '1'
    }
    $unsetVariables = @('ANTHROPIC_API_KEY','ANTHROPIC_CUSTOM_HEADERS','CLAUDE_CODE_OAUTH_TOKEN',
        'CLAUDE_CODE_USE_BEDROCK','CLAUDE_CODE_USE_VERTEX','CLAUDE_CODE_USE_FOUNDRY',
        'CLAUDE_CODE_USE_MANTLE','CLAUDE_CODE_USE_ANTHROPIC_AWS')
    if ($NoLaunch) {
        [pscustomobject]@{
            ExecutablePath=$clientPath; Model=$alias; BaseUrl=$baseUrl
            Folder=$(if ($Folder) { [IO.Path]::GetFullPath($Folder) } else { $defaultFolder })
            Environment=$processEnvironment; UnsetVariables=$unsetVariables
        }
        return
    }
    if (-not (Test-Path -LiteralPath $clientPath -PathType Leaf)) {
        throw 'The file-agent client is not installed yet. Check ClaudeCode\client.json or install Claude Code first.'
    }
    if ([string]::IsNullOrWhiteSpace($Folder)) {
        Add-Type -AssemblyName System.Windows.Forms
        New-Item -ItemType Directory -Path $defaultFolder -Force | Out-Null
        $picker = New-Object System.Windows.Forms.FolderBrowserDialog
        $picker.Description = 'Choose the folder you want Local AI to read and edit.'
        $picker.SelectedPath = $defaultFolder
        $picker.ShowNewFolderButton = $true
        try {
            if ($picker.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { return }
            $Folder = $picker.SelectedPath
        } finally { $picker.Dispose() }
    }
    $workDirectory = Get-Item -LiteralPath $Folder
    if (-not $workDirectory.PSIsContainer) { throw 'Choose a folder, not a file.' }
    $workPath = $workDirectory.FullName
    Write-Host ('Working folder: ' + $workPath)
    Write-Host ('Local model: ' + $alias)
    if ([int]$config.contextLength -lt 32768) {
        Write-Host 'This model has a short context window. File tasks may need a larger context setting.' -ForegroundColor Yellow
    }
    Write-Host 'Starting the local model. A large model can take several minutes to load...'
    & (Join-Path $PSScriptRoot 'Start-LocalAI.ps1') -NoBrowser
    if (-not $?) { throw 'The local model launcher could not start.' }
    $deadline = [DateTime]::UtcNow.AddMinutes(25)
    $ready = $false
    while (-not $ready) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'The model did not become ready within 25 minutes. Check the model server logs.' }
        $state = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'run\server.json') -Raw | ConvertFrom-Json
        $server = Get-Process -Id ([int]$state.pid) -ErrorAction Stop
        if ($server.Path -ine [string]$config.serverPath -or
            $server.StartTime.ToUniversalTime().ToString('o') -ne [string]$state.startTimeUtc -or
            [string]$state.modelPath -ine [string]$config.modelPath) {
            throw 'The selected local model process changed. Start Local AI Files again after choosing the model.'
        }
        Write-Progress -Activity 'Loading Local AI for file work' -Status 'Waiting for the model to finish loading into memory...' -PercentComplete -1
        try { $ready = (Invoke-RestMethod -Uri ($baseUrl + '/health') -TimeoutSec 3).status -eq 'ok' }
        catch { $ready = $false }
        if (-not $ready) { Start-Sleep -Seconds 3 }
    }
    Write-Progress -Activity 'Loading Local AI for file work' -Completed
    $listeners = @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction Stop |
        Where-Object { $_.OwningProcess -eq $server.Id })
    if ($listeners.Count -eq 0) { throw 'The local model process does not own its API port.' }
    $models = Invoke-RestMethod -Uri ($baseUrl + '/v1/models') -TimeoutSec 5
    if (@($models.data | Where-Object { [string]$_.id -ceq $alias }).Count -eq 0) {
        throw 'The local server is not serving the selected model.'
    }
    New-Item -ItemType Directory -Path $profileDirectory -Force | Out-Null
    foreach ($name in $unsetVariables) { Remove-Item -LiteralPath ('Env:' + $name) -ErrorAction SilentlyContinue }
    foreach ($name in $processEnvironment.Keys) { Set-Item -LiteralPath ('Env:' + $name) -Value $processEnvironment[$name] }
    Write-Host 'Ready. Opening the file agent with normal permission prompts.'
    Write-Host 'The model is running on this PC; Claude Code is the file-work interface.'
    Push-Location -LiteralPath $workPath
    $clientExitCode = 0
    $fileInstructionsPath = Join-Path $PSScriptRoot 'File tool instructions.txt'
    if (-not (Test-Path -LiteralPath $fileInstructionsPath)) { throw 'The file-tool instructions are missing from the Local AI folder.' }
    $nativePreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $clientPath --restricted --strict-mcp-config --tools 'Read,Edit,Write,Glob,Grep' --permission-mode manual --model $alias --append-system-prompt-file $fileInstructionsPath
        $clientExitCode = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $nativePreference; Pop-Location }
    if ($clientExitCode -ne 0) { exit $clientExitCode }
} catch {
    Write-Progress -Activity 'Loading Local AI for file work' -Completed
    Write-Host ('Could not open Local AI Files: ' + $_.Exception.Message) -ForegroundColor Red
    exit 1
}
