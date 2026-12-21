param([switch]$StageOnly)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$drive = Split-Path $PSScriptRoot -Qualifier
if ($StageOnly) {
    # Do not run MSI/WinRM installation while Windows Setup holds its own setup locks.
    $scripts = 'C:\Windows\Setup\Scripts'
    New-Item -ItemType Directory -Path $scripts -Force | Out-Null
    @('@echo off', "powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$PSScriptRoot\bootstrap.ps1`" > C:\SPBLab-bootstrap.log 2>&1", 'exit /b 0') |
        Set-Content "$scripts\SetupComplete.cmd" -Encoding ASCII
    exit 0
}
$serial = New-Object IO.Ports.SerialPort 'COM1',115200,'None',8,'One'
$serial.Open()
function Write-Step([string]$message) {
    $line = "$(Get-Date -Format o) $message"
    $serial.WriteLine($line)
    Write-Output $line
}
trap { Write-Step ("FAILED: " + $_.Exception.Message); $serial.Close(); exit 1 }
Write-Step 'Protecting the owned VM credential'
$root = 'C:\SPBLab'
New-Item -ItemType Directory -Path $root -Force | Out-Null
Copy-Item "$drive\owner.secret" "$root\owner.secret"
if (Test-Path "$drive\service.secret") {
    Copy-Item "$drive\service.secret" "$root\service.secret"
    & icacls.exe "$root\service.secret" /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
    if ($LASTEXITCODE) { throw "Could not protect the disposable service credential." }
}
Copy-Item "$drive\control.secret" "$root\control.secret"
& icacls.exe "$root\owner.secret" /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not protect the disposable owner credential.' }
& icacls.exe "$root\control.secret" /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not protect the private hypervisor control credential.' }
Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem' -Name LongPathsEnabled -Type DWord -Value 1
Write-Step 'Extracting the verified application and PostgreSQL binaries'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory("$drive\bundle.zip", "$root\bundle")
Copy-Item "$drive\owner-task.ps1" "$root\owner-task.ps1"
Copy-Item "$drive\control-agent.ps1" "$root\control-agent.ps1"
Write-Step 'Installing the PostgreSQL VC runtime'
$vc = Start-Process "$drive\vc_redist.x64.exe" -ArgumentList '/install','/quiet','/norestart' -PassThru
if (-not $vc.WaitForExit(180000)) { $vc.Kill(); throw 'Owned VC runtime installation timed out.' }
if ($vc.ExitCode -notin @(0,3010)) { throw "VC runtime installation failed: $($vc.ExitCode)" }
Write-Step 'Granting binary execution access'
& icacls.exe "$root\bundle" /grant '*S-1-5-32-545:(OI)(CI)(RX)' /T /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not grant access to the owned bundle.' }
& powercfg.exe /hibernate off
Write-Step 'Registering private hypervisor control'
# The SQL pair has no DHCP. Its inbound rules are scoped to the peer IP
# and do not depend on Windows completing network classification.
if (!(Test-Path "$root\service.secret")) {
    Get-NetConnectionProfile | Set-NetConnectionProfile -NetworkCategory Private
}
$controlAction = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File C:\SPBLab\control-agent.ps1'
$controlSettings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -StartWhenAvailable -MultipleInstances IgnoreNew
$triggers = @(New-ScheduledTaskTrigger -AtStartup)
if (Test-Path "$root\service.secret") {
    # Let SetupComplete exit even if the scheduler queues the first launch.
    # IgnoreNew prevents opening the serial port twice.
    $triggers += New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(3)
}
Register-ScheduledTask -TaskName 'SPBackupOwnedVM-Control' -Action $controlAction -Trigger $triggers `
    -Settings $controlSettings -User SYSTEM -RunLevel Highest | Out-Null
Start-ScheduledTask -TaskName 'SPBackupOwnedVM-Control'
$controlDeadline = (Get-Date).AddSeconds(60)
while (!(Test-Path "$root\service.secret") -and !(Test-Path "$root\control-ready.txt")) {
    if ((Get-Date) -gt $controlDeadline) { throw 'The owned COM2 control task did not become ready.' }
    Start-Sleep -Milliseconds 200
}
New-Item -ItemType Directory -Path "$root\results" -Force | Out-Null
# Remove only this generated answer after Windows has consumed it. The seed DVD is ejected by the host.
$answer = 'C:\Windows\Panther\unattend.xml'
if ((Test-Path $answer) -and (Get-Content $answer -Raw).Contains('SPBackup isolated VM')) { Remove-Item $answer -Force }
@{ ready = $true; version = (Get-CimInstance Win32_OperatingSystem).Version } | ConvertTo-Json | Set-Content "$root\ready.json" -Encoding UTF8
Write-Step 'Ready; waiting for Windows Setup to finish'
$serial.Close()
