param([string]$Folder = '', [switch]$NoLaunch, [string]$DesktopMcpConfigPath = '', [switch]$PrepareForChat, [ValidateRange(0,65535)][int]$ComputeRelayPort = 0)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PrepareForChat) { [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false) }

try {
    $config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'config.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $clientPath = Join-Path $env:USERPROFILE '.local\bin\claude.exe'
    $clientConfigPath = Join-Path $PSScriptRoot 'ClaudeCode\client.json'
    $clientConfig = $null
    if (Test-Path -LiteralPath $clientConfigPath -PathType Leaf) {
        $clientConfig = Get-Content -LiteralPath $clientConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($clientConfig.PSObject.Properties.Name -contains 'ExecutablePath' -and
            -not [string]::IsNullOrWhiteSpace([string]$clientConfig.ExecutablePath)) {
            $clientPath = [string]$clientConfig.ExecutablePath
        }
    }
    if (-not $NoLaunch -and -not $PrepareForChat -and $null -ne $clientConfig -and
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
            $config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'config.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        }
    }
    $port = [int]$config.port
    if ($ComputeRelayPort) {
        if (-not $PrepareForChat) { throw 'The private model connection is available from Local AI Chat.' }
        $port = $ComputeRelayPort
        $config.modelName = 'qwen3-4b-worker'
        $config.contextLength = 32768
        $config.reasoningMode = 'off'
        $config.compactChatPrompt = $true
        $config.chatMaxOutputTokens = 3072
    }
    if ($port -lt 1 -or $port -gt 65535) { throw 'The local model port is invalid.' }
    $alias = [string]$config.modelName
    if ([string]::IsNullOrWhiteSpace($alias)) { throw 'No local model is selected.' }
    $baseUrl = 'http://127.0.0.1:' + $port
    $resolvedMcpConfigPath = $DesktopMcpConfigPath
    if ([string]::IsNullOrWhiteSpace($resolvedMcpConfigPath) -and $null -ne $clientConfig -and
        $clientConfig.PSObject.Properties.Name -contains 'DesktopMcpConfigPath') {
        $resolvedMcpConfigPath = [string]$clientConfig.DesktopMcpConfigPath
    }
    if (-not [string]::IsNullOrWhiteSpace($resolvedMcpConfigPath)) {
        $resolvedMcpConfigPath = [IO.Path]::GetFullPath($resolvedMcpConfigPath)
    }
    $profileDirectory = if ($PrepareForChat) { Join-Path $PSScriptRoot 'ClaudeCode\chat-profile' }
        else { Join-Path $PSScriptRoot 'ClaudeCode\agent-profile' }
    $compactChatPrompt = $PrepareForChat -and ($config.PSObject.Properties.Name -contains 'compactChatPrompt') -and ($config.compactChatPrompt -eq $true)
    $outputBudget = [Math]::Max(1024, [Math]::Min(8192, [int]([int]$config.contextLength / 8)))
    if ($config.PSObject.Properties.Name -contains 'chatMaxOutputTokens') {
        $outputBudget = [int]$config.chatMaxOutputTokens
        if ($outputBudget -lt 512 -or $outputBudget -gt ([int]$config.contextLength / 2)) {
            throw 'The chat reply budget must fit within half of the selected context window.'
        }
    }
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
        CLAUDE_CODE_MAX_OUTPUT_TOKENS = [string]$outputBudget
        CLAUDE_CODE_MAX_CONTEXT_TOKENS = [string][int]$config.contextLength
        CLAUDE_CODE_FILE_READ_MAX_OUTPUT_TOKENS = '2200'
        BASH_MAX_OUTPUT_LENGTH = '8000'
        MAX_MCP_OUTPUT_TOKENS = '3000'
        CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC = '1'
        CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL = '1'
        CLAUDE_CODE_USE_POWERSHELL_TOOL = '1'
        ENABLE_TOOL_SEARCH = 'false'
        MCP_TIMEOUT = '120000'
    }
    if ([int]$config.contextLength -ge 32768) { $processEnvironment.CLAUDE_AUTOCOMPACT_PCT_OVERRIDE = '80' }
    if ($compactChatPrompt) { $processEnvironment.MAX_THINKING_TOKENS = [string][int]$config.reasoningBudget }
    if (($config.PSObject.Properties.Name -contains 'reasoningMode') -and $config.reasoningMode -eq 'off') {
        $processEnvironment.MAX_THINKING_TOKENS = '0'
    }
    $unsetVariables = @('ANTHROPIC_API_KEY','ANTHROPIC_CUSTOM_HEADERS','CLAUDE_CODE_OAUTH_TOKEN',
        'CLAUDE_CODE_USE_BEDROCK','CLAUDE_CODE_USE_VERTEX','CLAUDE_CODE_USE_FOUNDRY',
        'CLAUDE_CODE_USE_MANTLE','CLAUDE_CODE_USE_ANTHROPIC_AWS')
    if ($PrepareForChat -and [string]::IsNullOrWhiteSpace($Folder)) { $Folder = $defaultFolder }
    if ($NoLaunch) {
        [pscustomobject]@{
            ExecutablePath=$clientPath; Model=$alias; BaseUrl=$baseUrl
            Folder=$(if ($Folder) { [IO.Path]::GetFullPath($Folder) } else { $defaultFolder })
            Environment=$processEnvironment; UnsetVariables=$unsetVariables
            DesktopMcpConfigPath=$resolvedMcpConfigPath
            CompactChatPrompt=$compactChatPrompt
        }
        return
    }
    if (-not (Test-Path -LiteralPath $clientPath -PathType Leaf)) {
        throw 'The agent client is not installed yet. Check ClaudeCode\client.json or install Claude Code first.'
    }
    if ($resolvedMcpConfigPath -and -not (Test-Path -LiteralPath $resolvedMcpConfigPath -PathType Leaf)) {
        throw 'The configured desktop MCP file could not be found. Check DesktopMcpConfigPath in ClaudeCode\client.json.'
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
    if ($ComputeRelayPort) {
        $request = [Net.HttpWebRequest]::Create($baseUrl + '/v1/models')
        $request.Proxy = $null
        $request.AllowAutoRedirect = $false
        $request.Timeout = 10000
        $request.ReadWriteTimeout = 10000
        try {
            $response = $request.GetResponse()
            try {
                $reader = New-Object IO.StreamReader($response.GetResponseStream())
                try {
                    $buffer = New-Object char[] 16385
                    $count = $reader.ReadBlock($buffer, 0, $buffer.Length)
                    if ($count -eq 0 -or $count -ge $buffer.Length) { throw 'The model PC returned an invalid catalog.' }
                    $models = (-join $buffer[0..($count-1)]) | ConvertFrom-Json
                } finally { $reader.Dispose() }
            } finally { $response.Dispose() }
            if (@($models.data | Where-Object { [string]$_.id -ceq $alias }).Count -eq 0) {
                throw 'The paired PC is not serving the bundled model.'
            }
        } catch { throw ('The paired model PC is unavailable. Start Compute Host on that PC or switch to This PC in Connect. ' + $_.Exception.Message) }
    } else {
        Write-Host 'Starting the local model. A large model can take several minutes to load...'
        & (Join-Path $PSScriptRoot 'Start-LocalAI.ps1') -NoBrowser -NoDialogs:$PrepareForChat -RequireIdle:$PrepareForChat
        if (-not $?) { throw 'The local model launcher could not start.' }
        $deadline = [DateTime]::UtcNow.AddMinutes(25)
        $ready = $false
        while (-not $ready) {
            if ([DateTime]::UtcNow -ge $deadline) { throw 'The model did not become ready within 25 minutes. Check the model server logs.' }
            $state = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'run\server.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $server = Get-Process -Id ([int]$state.pid) -ErrorAction Stop
            if ($server.Path -ine [string]$config.serverPath -or
                $server.StartTime.ToUniversalTime().ToString('o') -ne [string]$state.startTimeUtc -or
                [string]$state.modelPath -ine [string]$config.modelPath) {
                throw 'The selected local model process changed. Start Local AI Agent again after choosing the model.'
            }
            Write-Progress -Activity 'Loading Local AI for agent work' -Status 'Waiting for the model to finish loading into memory...' -PercentComplete -1
            try { $ready = (Invoke-RestMethod -Uri ($baseUrl + '/health') -TimeoutSec 3).status -eq 'ok' }
            catch { $ready = $false }
            if (-not $ready) { Start-Sleep -Seconds 3 }
        }
        Write-Progress -Activity 'Loading Local AI for agent work' -Completed
        $listeners = @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction Stop |
            Where-Object { $_.OwningProcess -eq $server.Id })
        if ($listeners.Count -eq 0) { throw 'The local model process does not own its API port.' }
        $models = Invoke-RestMethod -Uri ($baseUrl + '/v1/models') -TimeoutSec 5
        if (@($models.data | Where-Object { [string]$_.id -ceq $alias }).Count -eq 0) {
            throw 'The local server is not serving the selected model.'
        }
    }
    New-Item -ItemType Directory -Path $profileDirectory -Force | Out-Null
    if ($PrepareForChat) {
        $plan = [pscustomobject]@{
            ExecutablePath=$clientPath; Model=$alias; BaseUrl=$baseUrl; Folder=$workPath
            Environment=$processEnvironment; UnsetVariables=$unsetVariables
            DesktopMcpConfigPath=$resolvedMcpConfigPath
            CompactChatPrompt=$compactChatPrompt
        }
        Write-Output ('LOCALAI_PLAN ' + ($plan | ConvertTo-Json -Depth 6 -Compress))
        return
    }
    foreach ($name in $unsetVariables) { Remove-Item -LiteralPath ('Env:' + $name) -ErrorAction SilentlyContinue }
    foreach ($name in $processEnvironment.Keys) { Set-Item -LiteralPath ('Env:' + $name) -Value $processEnvironment[$name] }
    Write-Host 'Ready. Opening the agent with normal permission prompts.'
    Write-Host 'The model is running on this PC; Claude Code is the agent interface.'
    if ($resolvedMcpConfigPath) {
        Write-Host 'The configured desktop MCP tools will be loaded by the client.'
    } else {
        Write-Host 'Desktop control is not configured yet. File tools and terminal commands are available.'
    }
    Push-Location -LiteralPath $workPath
    $clientExitCode = 0
    $agentInstructionsPath = Join-Path $PSScriptRoot 'Agent tool instructions.txt'
    if (-not (Test-Path -LiteralPath $agentInstructionsPath)) { throw 'The agent instructions are missing from the Local AI folder.' }
    $nativePreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $clientArguments = @('--strict-mcp-config', '--setting-sources', 'user', '--tools', 'default',
            '--permission-mode', 'manual', '--model', $alias,
            '--append-system-prompt-file', $agentInstructionsPath)
        if ($resolvedMcpConfigPath) { $clientArguments += @('--mcp-config', $resolvedMcpConfigPath) }
        & $clientPath @clientArguments
        $clientExitCode = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $nativePreference; Pop-Location }
    if ($clientExitCode -ne 0) { exit $clientExitCode }
} catch {
    Write-Progress -Activity 'Loading Local AI for agent work' -Completed
    if ($PrepareForChat) {
        [Console]::Error.WriteLine($_.Exception.Message)
        exit 1
    }
    Write-Host ('Could not open Local AI Agent: ' + $_.Exception.Message) -ForegroundColor Red
    exit 1
}

