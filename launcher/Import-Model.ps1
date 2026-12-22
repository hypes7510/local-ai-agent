param([string]$Path = '')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

$script:importerBusy = $false
$script:importerCancelRequested = $false
$script:importerLastUpdate = [DateTime]::MinValue
$script:importerRoot = $PSScriptRoot

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Import a model - Local AI'
$form.ClientSize = New-Object System.Drawing.Size(720, 510)
$form.MinimumSize = New-Object System.Drawing.Size(700, 550)
$form.StartPosition = 'CenterScreen'
$form.Font = New-Object System.Drawing.Font('Segoe UI', 10)
$form.BackColor = [System.Drawing.Color]::FromArgb(245, 247, 250)
$form.AutoScaleMode = [System.Windows.Forms.AutoScaleMode]::Font
$form.AllowDrop = $true

$heading = New-Object System.Windows.Forms.Label
$heading.Text = 'Add a model to Local AI'
$heading.Font = New-Object System.Drawing.Font('Segoe UI', 19, [System.Drawing.FontStyle]::Bold)
$heading.Location = New-Object System.Drawing.Point(25, 20)
$heading.Size = New-Object System.Drawing.Size(665, 42)
$heading.Anchor = 'Top, Left, Right'
$form.Controls.Add($heading)

$intro = New-Object System.Windows.Forms.Label
$intro.Text = 'Choose a downloaded GGUF model. Import makes a local copy and keeps your original file.'
$intro.Location = New-Object System.Drawing.Point(27, 70)
$intro.Size = New-Object System.Drawing.Size(660, 40)
$intro.Anchor = 'Top, Left, Right'
$form.Controls.Add($intro)

$dropPanel = New-Object System.Windows.Forms.Panel
$dropPanel.Location = New-Object System.Drawing.Point(27, 118)
$dropPanel.Size = New-Object System.Drawing.Size(666, 88)
$dropPanel.BorderStyle = 'FixedSingle'
$dropPanel.BackColor = [System.Drawing.Color]::White
$dropPanel.AllowDrop = $true
$dropPanel.Anchor = 'Top, Left, Right'
$dropLabel = New-Object System.Windows.Forms.Label
$dropLabel.Text = "Drop one .gguf file here`r`nor use Browse below"
$dropLabel.TextAlign = 'MiddleCenter'
$dropLabel.Dock = 'Fill'
$dropLabel.AllowDrop = $true
$dropLabel.ForeColor = [System.Drawing.Color]::FromArgb(65, 85, 115)
$dropPanel.Controls.Add($dropLabel)
$form.Controls.Add($dropPanel)

$sourceBox = New-Object System.Windows.Forms.TextBox
$sourceBox.Location = New-Object System.Drawing.Point(27, 220)
$sourceBox.Size = New-Object System.Drawing.Size(555, 28)
$sourceBox.Anchor = 'Top, Left, Right'
$sourceBox.AllowDrop = $true
$sourceBox.Text = $Path
$form.Controls.Add($sourceBox)

$browseButton = New-Object System.Windows.Forms.Button
$browseButton.Text = 'Browse...'
$browseButton.Location = New-Object System.Drawing.Point(592, 217)
$browseButton.Size = New-Object System.Drawing.Size(101, 33)
$browseButton.Anchor = 'Top, Right'
$form.Controls.Add($browseButton)

$useNext = New-Object System.Windows.Forms.CheckBox
$useNext.Text = 'Use this model next time I start Local AI'
$useNext.Checked = $true
$useNext.Location = New-Object System.Drawing.Point(28, 265)
$useNext.Size = New-Object System.Drawing.Size(650, 28)
$useNext.Anchor = 'Top, Left, Right'
$form.Controls.Add($useNext)

$replacePrevious = New-Object System.Windows.Forms.CheckBox
$replacePrevious.Text = 'Keep only this model (remove Qwen / previous models after it loads)'
$replacePrevious.Checked = $false
$replacePrevious.Location = New-Object System.Drawing.Point(28, 297)
$replacePrevious.Size = New-Object System.Drawing.Size(650, 32)
$replacePrevious.Anchor = 'Top, Left, Right'
$form.Controls.Add($replacePrevious)
$replacePrevious.Add_CheckedChanged({
    if ($replacePrevious.Checked) { $useNext.Checked = $true }
    $useNext.Enabled = -not $script:importerBusy -and -not $replacePrevious.Checked
})

$progressBar = New-Object System.Windows.Forms.ProgressBar
$progressBar.Location = New-Object System.Drawing.Point(28, 347)
$progressBar.Size = New-Object System.Drawing.Size(664, 15)
$progressBar.Anchor = 'Top, Left, Right'
$form.Controls.Add($progressBar)

$statusLabel = New-Object System.Windows.Forms.Label
$statusLabel.Text = 'Ready. Large files can take several minutes to copy.'
$statusLabel.Location = New-Object System.Drawing.Point(27, 372)
$statusLabel.Size = New-Object System.Drawing.Size(665, 45)
$statusLabel.Anchor = 'Top, Left, Right'
$statusLabel.ForeColor = [System.Drawing.Color]::FromArgb(55, 75, 100)
$form.Controls.Add($statusLabel)

$formatNote = New-Object System.Windows.Forms.Label
$formatNote.Text = 'Other model formats need conversion to GGUF first. Hardware fit is checked when the model first loads.'
$formatNote.Location = New-Object System.Drawing.Point(27, 425)
$formatNote.Size = New-Object System.Drawing.Size(440, 58)
$formatNote.Anchor = 'Bottom, Left, Right'
$formatNote.Font = New-Object System.Drawing.Font('Segoe UI', 9)
$formatNote.ForeColor = [System.Drawing.Color]::FromArgb(95, 108, 125)
$form.Controls.Add($formatNote)

$showModelsButton = New-Object System.Windows.Forms.Button
$showModelsButton.Text = 'Show models'
$showModelsButton.Location = New-Object System.Drawing.Point(475, 442)
$showModelsButton.Size = New-Object System.Drawing.Size(105, 36)
$showModelsButton.Anchor = 'Bottom, Right'
$form.Controls.Add($showModelsButton)

$importButton = New-Object System.Windows.Forms.Button
$importButton.Text = 'Import model'
$importButton.Location = New-Object System.Drawing.Point(590, 442)
$importButton.Size = New-Object System.Drawing.Size(103, 36)
$importButton.Anchor = 'Bottom, Right'
$importButton.BackColor = [System.Drawing.Color]::FromArgb(35, 92, 168)
$importButton.ForeColor = [System.Drawing.Color]::White
$importButton.FlatStyle = 'Flat'
$form.Controls.Add($importButton)
$form.AcceptButton = $importButton

$browseButton.Add_Click({
    $dialog = New-Object System.Windows.Forms.OpenFileDialog
    $dialog.Title = 'Choose a downloaded GGUF model'
    $dialog.Filter = 'GGUF model files (*.gguf)|*.gguf'
    $dialog.CheckFileExists = $true
    $dialog.Multiselect = $false
    try {
        if ($dialog.ShowDialog($form) -eq [System.Windows.Forms.DialogResult]::OK) {
            $sourceBox.Text = $dialog.FileName
            $statusLabel.Text = 'Ready to import. Your original file will be kept.'
        }
    } finally { $dialog.Dispose() }
})

$dragEnter = {
    param($sender, $eventArgs)
    $eventArgs.Effect = [System.Windows.Forms.DragDropEffects]::None
    if ($script:importerBusy) { return }
    if ($eventArgs.Data.GetDataPresent([System.Windows.Forms.DataFormats]::FileDrop)) {
        $files = @($eventArgs.Data.GetData([System.Windows.Forms.DataFormats]::FileDrop))
        if ($files.Count -eq 1 -and [IO.Path]::GetExtension([string]$files[0]) -ieq '.gguf') {
            $eventArgs.Effect = [System.Windows.Forms.DragDropEffects]::Copy
        }
    }
}
$dragDrop = {
    param($sender, $eventArgs)
    if ($script:importerBusy) { return }
    $files = @($eventArgs.Data.GetData([System.Windows.Forms.DataFormats]::FileDrop))
    if ($files.Count -eq 1 -and [IO.Path]::GetExtension([string]$files[0]) -ieq '.gguf') {
        $sourceBox.Text = [string]$files[0]
        $statusLabel.Text = 'Ready to import. Your original file will be kept.'
        $form.Activate()
    }
}
foreach ($dropTarget in @($form, $dropPanel, $dropLabel, $sourceBox)) {
    $dropTarget.Add_DragEnter($dragEnter)
    $dropTarget.Add_DragDrop($dragDrop)
}

$showModelsButton.Add_Click({
    if ($script:importerBusy) {
        $script:importerCancelRequested = $true
        $showModelsButton.Enabled = $false
        $statusLabel.Text = 'Cancelling...'
        return
    }
    $modelsDirectory = Join-Path $script:importerRoot 'Models'
    if (Test-Path -LiteralPath $modelsDirectory -PathType Container) {
        Start-Process -FilePath 'explorer.exe' -ArgumentList ('"' + $modelsDirectory + '"')
    } else {
        $statusLabel.Text = 'The Models folder will be created when you import your first model.'
    }
})

$form.Add_FormClosing({
    param($sender, $eventArgs)
    if ($script:importerBusy) {
        $eventArgs.Cancel = $true
        $script:importerCancelRequested = $true
        $showModelsButton.Enabled = $false
        $statusLabel.Text = 'Cancelling... You can close this window when the import stops.'
    }
})

$importButton.Add_Click({
    if ($script:importerBusy) { return }
    $sourcePath = $sourceBox.Text.Trim().Trim('"')
    if ([string]::IsNullOrWhiteSpace($sourcePath)) {
        $statusLabel.Text = 'Choose a GGUF file with Browse, or drop one above.'
        $sourceBox.Focus()
        return
    }
    $script:importerBusy = $true
    $script:importerCancelRequested = $false
    foreach ($control in @($sourceBox, $browseButton, $useNext, $replacePrevious, $importButton)) { $control.Enabled = $false }
    $showModelsButton.Text = 'Cancel import'
    $showModelsButton.Enabled = $true
    $progressBar.Style = 'Marquee'
    $statusLabel.Text = 'Checking the model file...'
    $form.UseWaitCursor = $true
    [System.Windows.Forms.Application]::DoEvents()
    try {
        . (Join-Path $script:importerRoot 'ModelLibrary.ps1')
        $script:importerLastUpdate = [DateTime]::MinValue
        $progressCallback = {
            param($update)
            if ($script:importerCancelRequested) {
                throw (New-Object System.OperationCanceledException -ArgumentList 'Import cancelled. Your original file was kept.')
            }
            if (([DateTime]::UtcNow - $script:importerLastUpdate).TotalMilliseconds -lt 100 -and [double]$update.Percent -lt 99) { return }
            $script:importerLastUpdate = [DateTime]::UtcNow
            if ($null -ne $update.Percent -and [double]$update.Percent -ge 0) {
                $progressBar.Style = 'Continuous'
                $progressBar.Value = [Math]::Max(0, [Math]::Min(100, [int]$update.Percent))
                if ([double]$update.Percent -ge 99) { $showModelsButton.Enabled = $false }
            } else { $progressBar.Style = 'Marquee' }
            if (-not [string]::IsNullOrWhiteSpace([string]$update.Message)) { $statusLabel.Text = [string]$update.Message }
            [System.Windows.Forms.Application]::DoEvents()
            if ($script:importerCancelRequested -and [double]$update.Percent -lt 100) {
                throw (New-Object System.OperationCanceledException -ArgumentList 'Import cancelled. Your original file was kept.')
            }
        }
        $result = Import-LocalAIModel -Path $sourcePath -Root $script:importerRoot `
            -Activate:([bool]$useNext.Checked) -ReplaceExisting:([bool]$replacePrevious.Checked) -ProgressCallback $progressCallback
        $progressBar.Style = 'Continuous'
        $progressBar.Value = 100
        if (-not [string]::IsNullOrWhiteSpace($result.ReplacementWarning)) {
            $statusLabel.Text = 'Model imported and selected. Previous models were kept because removal could not be scheduled.'
            [System.Windows.Forms.MessageBox]::Show($form, $result.ReplacementWarning, 'Previous models were kept',
                [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
        } elseif ($replacePrevious.Checked -and $result.PendingReplacement) {
            $statusLabel.Text = 'Imported. Click Start Local AI. Previous models will be removed only after the new model loads successfully.'
        } elseif ($replacePrevious.Checked) {
            $statusLabel.Text = 'This is already the only model in your library. No previous models need removal.'
        } else {
            $action = if ($result.AlreadyImported) { 'Already in your library' } else { 'Imported' }
            $statusLabel.Text = "$action`: $($result.DisplayName)."
            if ($useNext.Checked) { $statusLabel.Text += ' Selected for the next start.' }
            $statusLabel.Text += ' Any model running now was left alone.'
        }
    } catch {
        $progressBar.Style = 'Continuous'
        $progressBar.Value = 0
        if ($script:importerCancelRequested -or $_.Exception -is [System.OperationCanceledException]) {
            $statusLabel.Text = 'Import cancelled. Your original file was kept.'
        } else {
            $statusLabel.Text = 'Import could not finish. Your original file was kept.'
            [System.Windows.Forms.MessageBox]::Show($form, [string]$_.Exception.Message, 'Could not import model',
                [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
        }
    } finally {
        $script:importerBusy = $false
        $script:importerCancelRequested = $false
        $showModelsButton.Text = 'Show models'
        $form.UseWaitCursor = $false
        foreach ($control in @($sourceBox, $browseButton, $replacePrevious, $importButton, $showModelsButton)) { $control.Enabled = $true }
        $useNext.Enabled = -not $replacePrevious.Checked
    }
})

try { [void]$form.ShowDialog() } finally { $form.Dispose() }
