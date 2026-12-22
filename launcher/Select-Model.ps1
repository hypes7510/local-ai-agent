$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()
$script:selectorRoot = $PSScriptRoot

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Choose a model - Local AI'
$form.ClientSize = New-Object System.Drawing.Size(720, 535)
$form.MinimumSize = New-Object System.Drawing.Size(700, 575)
$form.StartPosition = 'CenterScreen'
$form.Font = New-Object System.Drawing.Font('Segoe UI', 10)
$form.BackColor = [System.Drawing.Color]::FromArgb(245, 247, 250)
$form.AutoScaleMode = [System.Windows.Forms.AutoScaleMode]::Font

$heading = New-Object System.Windows.Forms.Label
$heading.Text = 'Choose your next model'
$heading.Font = New-Object System.Drawing.Font('Segoe UI', 19, [System.Drawing.FontStyle]::Bold)
$heading.Location = New-Object System.Drawing.Point(25, 20)
$heading.Size = New-Object System.Drawing.Size(665, 42)
$heading.Anchor = 'Top, Left, Right'
$form.Controls.Add($heading)

$intro = New-Object System.Windows.Forms.Label
$intro.Text = 'Choose a model, then click Start Local AI to load it. Your current model keeps running until then.'
$intro.Location = New-Object System.Drawing.Point(27, 70)
$intro.Size = New-Object System.Drawing.Size(660, 42)
$intro.Anchor = 'Top, Left, Right'
$form.Controls.Add($intro)

$modelList = New-Object System.Windows.Forms.ListBox
$modelList.Location = New-Object System.Drawing.Point(27, 123)
$modelList.Size = New-Object System.Drawing.Size(665, 180)
$modelList.Anchor = 'Top, Left, Right'
$modelList.DisplayMember = 'Label'
$modelList.IntegralHeight = $false
$modelList.ItemHeight = 27
$modelList.HorizontalScrollbar = $true
$form.Controls.Add($modelList)

$architectureLabel = New-Object System.Windows.Forms.Label
$architectureLabel.Text = 'Select a model to see its details.'
$architectureLabel.Location = New-Object System.Drawing.Point(27, 318)
$architectureLabel.Size = New-Object System.Drawing.Size(665, 24)
$architectureLabel.Anchor = 'Top, Left, Right'
$architectureLabel.ForeColor = [System.Drawing.Color]::FromArgb(65, 85, 115)
$form.Controls.Add($architectureLabel)

$pathLabel = New-Object System.Windows.Forms.Label
$pathLabel.Text = 'Model file'
$pathLabel.Location = New-Object System.Drawing.Point(27, 350)
$pathLabel.Size = New-Object System.Drawing.Size(665, 22)
$form.Controls.Add($pathLabel)

$pathBox = New-Object System.Windows.Forms.TextBox
$pathBox.ReadOnly = $true
$pathBox.Multiline = $true
$pathBox.Location = New-Object System.Drawing.Point(27, 376)
$pathBox.Size = New-Object System.Drawing.Size(665, 48)
$pathBox.Anchor = 'Top, Left, Right'
$pathBox.BackColor = [System.Drawing.Color]::White
$pathBox.ScrollBars = 'Vertical'
$form.Controls.Add($pathBox)

$statusLabel = New-Object System.Windows.Forms.Label
$statusLabel.Text = 'Loading your model library...'
$statusLabel.Location = New-Object System.Drawing.Point(27, 439)
$statusLabel.Size = New-Object System.Drawing.Size(665, 38)
$statusLabel.Anchor = 'Top, Left, Right'
$statusLabel.ForeColor = [System.Drawing.Color]::FromArgb(55, 75, 100)
$form.Controls.Add($statusLabel)

$openFolderButton = New-Object System.Windows.Forms.Button
$openFolderButton.Text = 'Open model folder'
$openFolderButton.Location = New-Object System.Drawing.Point(27, 484)
$openFolderButton.Size = New-Object System.Drawing.Size(150, 35)
$openFolderButton.Anchor = 'Bottom, Left'
$openFolderButton.Enabled = $false
$form.Controls.Add($openFolderButton)

$closeButton = New-Object System.Windows.Forms.Button
$closeButton.Text = 'Close'
$closeButton.Location = New-Object System.Drawing.Point(463, 484)
$closeButton.Size = New-Object System.Drawing.Size(80, 35)
$closeButton.Anchor = 'Bottom, Right'
$form.Controls.Add($closeButton)

$selectButton = New-Object System.Windows.Forms.Button
$selectButton.Text = 'Use selected model'
$selectButton.Location = New-Object System.Drawing.Point(553, 484)
$selectButton.Size = New-Object System.Drawing.Size(140, 35)
$selectButton.Anchor = 'Bottom, Right'
$selectButton.BackColor = [System.Drawing.Color]::FromArgb(35, 92, 168)
$selectButton.ForeColor = [System.Drawing.Color]::White
$selectButton.FlatStyle = 'Flat'
$selectButton.Enabled = $false
$form.Controls.Add($selectButton)
$form.AcceptButton = $selectButton
$form.CancelButton = $closeButton

$script:selectorLibraryError = $null
try { . (Join-Path $script:selectorRoot 'ModelLibrary.ps1') }
catch { $script:selectorLibraryError = [string]$_.Exception.Message }

$modelList.Add_SelectedIndexChanged({
    $item = $modelList.SelectedItem
    $selected = $null -ne $item
    $selectButton.Enabled = $selected
    $openFolderButton.Enabled = $selected
    if ($selected) {
        $architectureLabel.Text = "Architecture: $($item.Profile.Architecture)"
        $pathBox.Text = [string]$item.Profile.ModelPath
        $statusLabel.Text = 'Ready. Selection takes effect the next time you start Local AI.'
    }
})

$openFolderButton.Add_Click({
    $item = $modelList.SelectedItem
    if ($null -eq $item) { return }
    $directory = Split-Path -Parent ([string]$item.Profile.ModelPath)
    if (Test-Path -LiteralPath $directory -PathType Container) {
        Start-Process -FilePath 'explorer.exe' -ArgumentList ('"' + $directory + '"')
    } else { $statusLabel.Text = 'This model folder could not be found.' }
})

$selectButton.Add_Click({
    $item = $modelList.SelectedItem
    if ($null -eq $item) { return }
    try {
        $selectedProfile = Set-LocalAIModelProfile -Root $script:selectorRoot -ProfilePath $item.Profile.ProfilePath
        $statusLabel.Text = "Selected $($selectedProfile.DisplayName). Click Start Local AI to load it."
    } catch {
        [System.Windows.Forms.MessageBox]::Show($form, [string]$_.Exception.Message, 'Could not select model',
            [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
    }
})

$closeButton.Add_Click({ $form.Close() })

$form.Add_Shown({
    try {
        if ($null -ne $script:selectorLibraryError) { throw $script:selectorLibraryError }
        Initialize-LocalAIModelLibrary -Root $script:selectorRoot | Out-Null
        $profiles = @(Get-LocalAIModelProfiles -Root $script:selectorRoot | Sort-Object DisplayName)
        $activePath = ''
        try {
            $activeConfig = Get-Content -LiteralPath (Join-Path $script:selectorRoot 'config.json') -Raw | ConvertFrom-Json
            $activePath = [string]$activeConfig.modelPath
        } catch { }
        $activeIndex = -1
        foreach ($profile in $profiles) {
            $sizeGB = [Math]::Round([double]$profile.ModelBytes / 1000000000, 1)
            $label = "$($profile.DisplayName)  -  $sizeGB GB"
            $index = $modelList.Items.Add([pscustomobject]@{ Label = $label; Profile = $profile })
            if ([string]$profile.ModelPath -ieq $activePath) { $activeIndex = $index }
        }
        if ($modelList.Items.Count -eq 0) {
            $statusLabel.Text = 'No models found. Open Import Model to add a downloaded GGUF file.'
        } elseif ($activeIndex -ge 0) {
            $modelList.SelectedIndex = $activeIndex
            $statusLabel.Text = 'Your current selection is highlighted.'
        } else { $modelList.SelectedIndex = 0 }
    } catch {
        $statusLabel.Text = 'The model library could not be opened.'
        [System.Windows.Forms.MessageBox]::Show($form, [string]$_.Exception.Message, 'Could not open model library',
            [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
    }
})

try { [void]$form.ShowDialog() } finally { $form.Dispose() }
