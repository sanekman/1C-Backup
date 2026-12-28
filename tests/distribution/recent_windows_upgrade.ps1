$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$baseline = $env:SPBACKUP_UPGRADE_BASELINE
$expected = $env:CANDIDATE_SHA256
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:SPBACKUP_UPGRADE_SMOKE -ne '1' -or
    $expected -notmatch '^[a-fA-F0-9]{64}$') { throw 'Requires isolated Windows CI and a pinned candidate checksum.' }
$baselineHash = switch ($baseline) {
    '0.2.0-alpha.35' { '6d8064c9d7f749e6a15bd62a7d0529adf0cea481149d25d383183edea8cffc00' }
    '0.2.0-alpha.41' { 'f292545fff2601ef051b97ebce2e2869c9c1afde5b8e0a40a27644e0c6e613b8' }
    '0.2.0-alpha.43' { 'cc8ca529a1a65fe3acd6cbe158397cb60cb2906cf9916e340922ddbf5915c618' }
    default { throw 'Unexpected baseline.' }
}
$candidate = $baseline -eq '0.2.0-alpha.43'
$version = if ($candidate) { '0.2.0-alpha.44' } else { '0.2.0-alpha.42' }
$install = Join-Path $env:ProgramFiles 'SP Backup'
$profile = Join-Path $env:LOCALAPPDATA 'OneCBackup'
if ((Test-Path $install) -or (Test-Path $profile) -or (Get-Service OneCBackupAgent -ErrorAction SilentlyContinue)) {
    throw 'Requires a clean Windows runner.'
}
$work = (New-Item -ItemType Directory (Join-Path $env:RUNNER_TEMP ('upgrade-' + [guid]::NewGuid()))).FullName
function Get-Installer($tagVersion, $hash) {
    $name = "SP-Backup-$tagVersion-windows-x64-setup.exe"
    gh release download "v$tagVersion" -p $name -D $work | Out-Host
    $path = Join-Path $work $name
    if ((Get-FileHash -LiteralPath $path).Hash -ne $hash) { throw "Installer checksum mismatch for $tagVersion." }
    return $path
}
function Install-Agent($path) {
    Write-Host "Installing $([IO.Path]::GetFileName($path))"
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', ('/DIR="' + $install + '"'))
    $process = Start-Process -FilePath $path -ArgumentList $arguments -PassThru
    if (!$process.WaitForExit(180000)) { $process.Kill(); throw 'Installer did not exit within three minutes.' }
    if ($process.ExitCode -ne 0) { throw "Installer failed with exit code $($process.ExitCode)." }
}
function Build-Probe($name) {
    $folder = Join-Path $work $name
    dotnet build tests/WindowsUpgradeProbe -c Release --no-incremental "-p:InstalledAgentDirectory=$install" -o $folder | Out-Host
    return Join-Path $folder 'WindowsUpgradeProbe.dll'
}
$oldInstaller = Get-Installer $baseline $baselineHash
Install-Agent $oldInstaller
if ((Get-Content (Join-Path $install 'VERSION.txt') -Raw).Trim() -ne $baseline) { throw 'Unexpected installed baseline.' }
$state = Join-Path $work 'profile-fixture'
$oldProbe = Build-Probe 'old'
dotnet $oldProbe prepare $state $install
$fixture = Get-Content (Join-Path $state 'fixture.json') -Raw | ConvertFrom-Json
& (Join-Path $install 'SPBackup.Agent.exe') --run-job $fixture.JobId --data-dir $profile
dotnet $oldProbe snapshot $state $install

if ($candidate) {
    $savedProfile = Join-Path $work 'saved-profile'
    Copy-Item -LiteralPath $profile -Destination $savedProfile -Recurse
    $installer = $env:SPBACKUP_CANDIDATE_INSTALLER
    if ((Get-FileHash -LiteralPath $installer).Hash -ne $expected) { throw 'Candidate checksum mismatch.' }
    Install-Agent $installer
} elseif ($baseline -eq '0.2.0-alpha.41') {
    $updates = (New-Item -ItemType Directory (Join-Path $work 'updates')).FullName
    dotnet run --project published-source/tests/updates/PublishedUpdateProbe.csproj -- $baseline $version $updates
    $installer = Join-Path $updates ($expected.ToLowerInvariant() + '.exe')
    if ((Get-FileHash -LiteralPath $installer).Hash -ne $expected) { throw 'Downloaded update checksum mismatch.' }
    $planPath = Join-Path $updates 'plan.json'
    @{
        Installer = $installer
        Size = (Get-Item -LiteralPath $installer).Length
        Sha256 = $expected
        ParentId = $PID
        ParentStartedTicks = 0
        InstallDirectory = $install
        InstallerKind = 'inno'
        Version = $version
        Restart = $false
    } | ConvertTo-Json | Set-Content -LiteralPath $planPath
    & ./published-source/src/SPBackup.Desktop/UpdateHandoff.ps1
    if (!(Get-Content (Join-Path $updates 'update-result.json') -Raw | ConvertFrom-Json).Success) {
        throw 'Update handoff did not report success.'
    }
} else {
    $installer = Get-Installer $version $expected
    Install-Agent $installer
}
if ((Get-Content (Join-Path $install 'VERSION.txt') -Raw).Trim() -ne $version) { throw 'Unexpected version after upgrade.' }
$newProbe = Build-Probe 'new'
dotnet $newProbe verify-one $state $install
if ($candidate) {
    $scheduled = $env:SPBACKUP_VERIFY_UPGRADE_SCHEDULE -eq '1'
    $agent = Join-Path $install 'SPBackup.Agent.exe'
    if ($scheduled) {
        $due = [DateTimeOffset]$fixture.DueUtc
        if ([DateTimeOffset]::UtcNow -ge $due) { throw 'Upgrade missed the scheduled slot.' }
        $process = Start-Process $agent -ArgumentList @('--run','--quiet','--poll-seconds','1','--data-dir',('"'+$profile+'"')) -PassThru
        try {
            while ([DateTimeOffset]::UtcNow -lt $due.AddMinutes(2)) {
                if ($process.HasExited) { throw 'Background agent exited before completing the slot.' }
                try { $runs = @(Get-Content (Join-Path $profile 'runs.json') -Raw | ConvertFrom-Json) }
                catch { $runs = @() }
                if ($runs.Count -eq 2 -and $runs[0].FinishedUtc -and $runs[1].FinishedUtc) { break }
                Start-Sleep -Seconds 1
            }
        } finally {
            & $agent --stop --data-dir $profile
            if (!$process.WaitForExit(30000)) { throw 'Background agent did not stop.' }
        }
    } else {
        & $agent --run-job $fixture.JobId --data-dir $profile
    }
    dotnet $newProbe verify-two $state $install
    $uninstaller = Join-Path $install 'unins000.exe'
    $process = Start-Process $uninstaller -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') -PassThru
    if (!$process.WaitForExit(180000) -or $process.ExitCode -ne 0) { throw 'Candidate uninstall failed.' }
    Move-Item -LiteralPath $profile -Destination (Join-Path $work 'candidate-profile')
    Copy-Item -LiteralPath $savedProfile -Destination $profile -Recurse
    Install-Agent $oldInstaller
    if ((Get-Content (Join-Path $install 'VERSION.txt') -Raw).Trim() -ne $baseline) { throw 'Unexpected rollback version.' }
    dotnet $oldProbe verify-one $state $install
    @{success=$true; source=$env:GITHUB_SHA; baseline=$baseline; candidate=$version;
        sha256=$expected; scheduledAfterUpgrade=$scheduled; restoredAfterUpgrade=$true; savedProfileRestored=$true} |
        ConvertTo-Json | Set-Content artifacts/alpha44-upgrade-result.json
}
dotnet $newProbe cleanup $state $install
