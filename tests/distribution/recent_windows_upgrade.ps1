$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$baseline = $env:SPBACKUP_UPGRADE_BASELINE
$expected = $env:CANDIDATE_SHA256
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:SPBACKUP_UPGRADE_SMOKE -ne '1' -or
    $expected -notmatch '^[a-fA-F0-9]{64}$') { throw 'Requires isolated Windows CI and a pinned candidate checksum.' }
$baselineHash = switch ($baseline) {
    '0.2.0-alpha.35' { '6d8064c9d7f749e6a15bd62a7d0529adf0cea481149d25d383183edea8cffc00' }
    '0.2.0-alpha.41' { 'f292545fff2601ef051b97ebce2e2869c9c1afde5b8e0a40a27644e0c6e613b8' }
    default { throw 'Unexpected baseline.' }
}
$version = '0.2.0-alpha.42'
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

if ($baseline -eq '0.2.0-alpha.41') {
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
dotnet $newProbe cleanup $state $install
