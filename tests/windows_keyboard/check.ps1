# Only on an ephemeral GitHub-hosted runner. Never inject keys into a user's session.
$ErrorActionPreference = 'Stop'
$profilePath = Join-Path $env:LOCALAPPDATA 'OneCBackup'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or (Test-Path $profilePath) -or (Get-Process SPBackup.Desktop,SPBackup.Agent -ErrorAction SilentlyContinue)) {
    throw 'A clean GitHub-hosted Windows runner is required.'
}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms,System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class DesktopFocus {
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
}
'@
$out = New-Item -ItemType Directory -Force artifacts/keyboard
$exe = "$env:RUNNER_TEMP\keyboard\SP-Backup\SPBackup.Desktop.exe"
$app = Start-Process $exe -PassThru
function Get-FocusId {
    try {
        $element = [Windows.Automation.AutomationElement]::FocusedElement
        if ($element -and $element.Current.ProcessId -eq $app.Id) {
            return $element.Current.AutomationId
        }
    } catch [Windows.Automation.ElementNotAvailableException] {
        # The native picker can rebuild its controls after changing folders.
    }
    return ''
}
function Send-Key([string]$key) {
    [uint32]$ownerId = 0
    [void][DesktopFocus]::GetWindowThreadProcessId([DesktopFocus]::GetForegroundWindow(), [ref]$ownerId)
    if ($ownerId -ne $app.Id) { throw 'SP Backup lost foreground focus.' }
    [Windows.Forms.SendKeys]::SendWait($key)
    Start-Sleep -Milliseconds 125
}
function Check-Focus([string]$expected) {
    $actual = Get-FocusId
    Write-Output "Expected $expected, focused $actual"
    if ($actual -ne $expected) { throw "Focus mismatch: $expected / $actual" }
}
function Find-ByTab([string]$expected) {
    for ($i=0; $i -lt 90; $i++) {
        if ((Get-FocusId) -eq $expected) { return }
        Send-Key '{TAB}'
    }
    throw "Tab did not reach $expected. Last focus: $(Get-FocusId)"
}
function Activate-ByTab([string]$id) {
    Find-ByTab $id
    Send-Key '{ENTER}'
}
function Set-TextByKeys([string]$id, [string]$value) {
    Find-ByTab $id
    Send-Key '^a'
    $escaped = [regex]::Replace($value, '[+^%~(){}\[\]]', { param($match) '{' + $match.Value + '}' })
    Send-Key $escaped
}
function Wait-ForCondition([scriptblock]$condition, [string]$failure) {
    for ($i=0; $i -lt 80; $i++) {
        if (& $condition) { return }
        Start-Sleep -Milliseconds 250
    }
    throw $failure
}
function Select-TestRow([string]$gridId) {
    $element = [Windows.Automation.AutomationElement]::FocusedElement
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    for ($i=0; $element -and $i -lt 12; $i++) {
        if ($element.Current.AutomationId -eq $gridId) { return }
        $element = $walker.GetParent($element)
    }
    for ($i=0; $i -lt 90; $i++) {
        Send-Key '{TAB}'
        $element = [Windows.Automation.AutomationElement]::FocusedElement
        for ($j=0; $element -and $j -lt 12; $j++) {
            if ($element.Current.AutomationId -eq $gridId) {
                Send-Key '{HOME}'
                Send-Key '{DOWN}'
                return
            }
            $element = $walker.GetParent($element)
        }
    }
    throw "Tab did not reach the $gridId table."
}
function Test-BackupAndRestore([string]$theme) {
    Write-Output "Filled profile: $theme"
    $fixture = Join-Path $env:RUNNER_TEMP "Keyboard-$theme"
    $source = New-Item -ItemType Directory (Join-Path $fixture 'Source') -Force
    $backup = New-Item -ItemType Directory (Join-Path $fixture 'Backup') -Force
    $restore = New-Item -ItemType Directory (Join-Path $fixture 'Restore') -Force
    $sample = Join-Path $source.FullName 'keyboard.txt'
    Set-Content -LiteralPath $sample -Value "SP Backup keyboard recovery: $theme"
    Activate-ByTab 'JobsNavigation'
    if ($theme -eq 'Light') { Activate-ByTab 'FirstJobButton' }
    else { Activate-ByTab 'NewJobButton' }
    Check-Focus 'JobName'
    Find-ByTab 'Kind'
    Send-Key '{HOME}'
    Send-Key '{DOWN 3}'
    Activate-ByTab 'NextStepButton'
    Check-Focus 'JobName'
    Set-TextByKeys 'JobName' "Keyboard $theme"
    Set-TextByKeys 'Source' $source.FullName
    Activate-ByTab 'NextStepButton'
    Set-TextByKeys 'Destination' $backup.FullName
    Activate-ByTab 'NextStepButton'
    Find-ByTab 'Schedule'
    Send-Key '{HOME}'
    Activate-ByTab 'NextStepButton'
    Activate-ByTab 'PreviousStepButton'
    Activate-ByTab 'NextStepButton'
    Save-View "$theme-filled-review"
    Activate-ByTab 'SaveButton'
    Wait-ForCondition { (Test-Path "$profilePath\jobs.json") -and ((Get-Content "$profilePath\jobs.json" -Raw) -match "Keyboard $theme") } 'Job was not saved.'
    Activate-ByTab 'RunButton'
    Wait-ForCondition { Get-ChildItem -LiteralPath $backup.FullName -Filter '*.zip' -Recurse | Select-Object -First 1 } 'No backup archive was written.'
    Activate-ByTab 'HistoryNavigation'
    Send-Key '^f'
    Set-TextByKeys 'HistorySearch' "Keyboard $theme"
    Select-TestRow 'RunHistory'
    Save-View "$theme-filled-history"
    Activate-ByTab 'CopiesNavigation'
    Send-Key '^f'
    Set-TextByKeys 'CopySearch' "Keyboard $theme"
    Select-TestRow 'Copies'
    Activate-ByTab 'RestoreFilesButton'
    Activate-ByTab 'PickFolderButton'
    Send-Key '%d'
    Send-Key $restore.FullName
    Send-Key '{ENTER}'
    $selected = $false
    for ($i=0; $i -lt 25; $i++) {
        try {
            $focus = [Windows.Automation.AutomationElement]::FocusedElement
            if ($focus.Current.ProcessId -eq $app.Id -and $focus.Current.Name -eq 'Select Folder') {
                Send-Key '{SPACE}'
                $selected = $true
                break
            }
        } catch [Windows.Automation.ElementNotAvailableException] {}
        Send-Key '{TAB}'
    }
    if (!$selected) { throw 'Tab did not reach Select Folder.' }
    Activate-ByTab 'ReviewButton'
    Save-View "$theme-filled-restore"
    Activate-ByTab 'RestoreButton'
    Wait-ForCondition { Get-ChildItem -LiteralPath $restore.FullName -Filter 'keyboard.txt' -Recurse | Select-Object -First 1 } 'No restored file.'
    $result = @(Get-ChildItem -LiteralPath $restore.FullName -Filter 'keyboard.txt' -Recurse)
    if ($result.Count -ne 1 -or (Get-FileHash $result[0].FullName).Hash -ne (Get-FileHash $sample).Hash) {
        throw 'Restored bytes differ from the source.'
    }
    Write-Output "Restored bytes verified: $theme"
}
function Save-View([string]$name) {
    [uint32]$ownerId = 0
    [void][DesktopFocus]::GetWindowThreadProcessId([DesktopFocus]::GetForegroundWindow(), [ref]$ownerId)
    if ($ownerId -ne $app.Id) { return }
    $bounds = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $image = New-Object Drawing.Bitmap $bounds.Width,$bounds.Height
    $graphics = [Drawing.Graphics]::FromImage($image)
    try {
        $graphics.CopyFromScreen(0,0,0,0,$bounds.Size)
        $image.Save((Join-Path $out.FullName "$name.png"),[Drawing.Imaging.ImageFormat]::Png)
    } finally { $graphics.Dispose(); $image.Dispose() }
}
try {
    for ($i=0; $i -lt 60 -and !$app.MainWindowHandle; $i++) { Start-Sleep -Milliseconds 500; $app.Refresh() }
    if (!$app.MainWindowHandle) { throw 'Missing main window.' }
    for ($i=0; $i -lt 30; $i++) {
        if ($app.HasExited) { throw "Desktop exited with code $($app.ExitCode)" }
        $app.Refresh()
        [void][DesktopFocus]::SetForegroundWindow($app.MainWindowHandle)
        Start-Sleep -Milliseconds 500
        if ($app.MainWindowTitle -like '*SP Backup*' -and [DesktopFocus]::GetForegroundWindow() -eq $app.MainWindowHandle) { break }
    }
    Start-Sleep -Seconds 2
    foreach ($theme in 'Light','Dark') {
        Find-ByTab 'JobsNavigation'
        Send-Key '{TAB}'
        Check-Focus 'CopiesNavigation'
        Send-Key '+{TAB}'
        Check-Focus 'JobsNavigation'
        Find-ByTab 'AgentNavigation'
        Send-Key ' '
        Find-ByTab 'ThemePicker'
        Send-Key '{HOME}'
        Send-Key '{DOWN}'
        if ($theme -eq 'Dark') { Send-Key '{DOWN}' }
        if ((Get-Content "$profilePath\desktop-theme.txt" -Raw).Trim() -ne $theme) { throw 'Theme change failed.' }
        Save-View "$theme-settings"
        foreach ($section in 'Background','Updates','Connections','Help','General') {
            Find-ByTab "${section}SettingsButton"
            Send-Key '{ENTER}'
            Save-View "$theme-$section"
        }
        Find-ByTab 'JobsNavigation'
        Send-Key '{ENTER}'
        Find-ByTab 'NewTaskOptionsButton'
        Send-Key '{ENTER}'
        Send-Key '{DOWN}'
        Save-View "$theme-menu"
        Send-Key '{ESC}'
        Check-Focus 'NewTaskOptionsButton'
        Find-ByTab 'FirstJobButton'
        Send-Key '{ENTER}'
        Check-Focus 'JobName'
        Save-View "$theme-wizard"
        Send-Key '{ESC}'
        Check-Focus 'FirstJobButton'
        Save-View "$theme-return"
        foreach ($section in 'Copies','History') {
            Find-ByTab "${section}Navigation"
            Send-Key '{ENTER}'
            Send-Key '^f'
            if ($section -eq 'Copies') { Check-Focus 'CopySearch' } else { Check-Focus 'HistorySearch' }
            Save-View "$theme-$section"
            if ($section -eq 'Copies') { Send-Key '{ESC}' }
        }
        Find-ByTab 'ExternalMonitoringButton'
        Send-Key '{ENTER}'
        Start-Sleep -Milliseconds 600
        if ([DesktopFocus]::GetForegroundWindow() -eq $app.MainWindowHandle) { throw 'SQL dialog did not open.' }
        Send-Key '{TAB}'
        Save-View "$theme-SQL"
        Send-Key '%{F4}'
        Check-Focus 'ExternalMonitoringButton'
    }
    foreach ($theme in 'Light','Dark') {
        Find-ByTab 'AgentNavigation'
        Send-Key ' '
        Find-ByTab 'ThemePicker'
        Send-Key '{HOME}'
        Send-Key '{DOWN}'
        if ($theme -eq 'Dark') { Send-Key '{DOWN}' }
        Test-BackupAndRestore $theme
    }
} catch {
    Save-View 'failure'
    throw
} finally {
    if (!$app.HasExited) { $app.Kill() }
}
