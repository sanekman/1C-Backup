$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Requires a clean GitHub-hosted Windows runner.' }
$installation = Join-Path $env:ProgramFiles 'SP Backup'
$profile = Join-Path $env:LOCALAPPDATA 'OneCBackup'
if ((Test-Path $installation) -or (Test-Path $profile) -or (Get-Service OneCBackupAgent -ErrorAction SilentlyContinue)) {
    throw 'Refusing to modify an existing SP Backup installation or profile.'
}
function Assert-Condition([bool]$condition, [string]$message) {
    if (!$condition) { throw $message }
}
$work = (New-Item -ItemType Directory (Join-Path $env:RUNNER_TEMP ('retention-upgrade-' + [guid]::NewGuid()))).FullName
$out = (New-Item -ItemType Directory -Force artifacts/retention-upgrade).FullName
function Install-PublishedAgent([string]$version) {
    $name = "SP-Backup-$version-windows-x64-setup.exe"
    if ($env:SPBACKUP_CANDIDATE_DIR -and $version -eq $env:EXPECTED_VERSION) {
        $installer = Join-Path $env:SPBACKUP_CANDIDATE_DIR $name
    } else {
        gh release download "v$version" -p "$name*" -D $work | Out-Host
        $installer = Join-Path $work $name
    }
    $hash = ((Get-Content "$installer.sha256" -Raw).Trim() -split '\s+')[0]
    Assert-Condition ((Get-FileHash -LiteralPath $installer).Hash -eq $hash) "Installer checksum mismatch for $version."
    $process = Start-Process -FilePath $installer -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-' -PassThru
    if (!$process.WaitForExit(180000)) { $process.Kill(); throw "Installer timed out for $version." }
    Assert-Condition ($process.ExitCode -eq 0) "Installer failed for $version."
    Assert-Condition ((Get-Content (Join-Path $installation 'VERSION.txt') -Raw).Trim() -eq $version) "Unexpected installed version."
}
function Read-Rows([string]$name) { Get-Content (Join-Path $profile $name) -Raw | ConvertFrom-Json -AsHashtable }
function New-TestBackup([string]$payload) {
    Set-Content -LiteralPath $baseFile -Value $payload
    & (Join-Path $installation 'SPBackup.Agent.exe') --run-job $jobId --data-dir $profile | Out-Host
    $run = @(Read-Rows 'runs.json' | Sort-Object StartedUtc -Descending)[0]
    Assert-Condition ($run.JobId -eq $jobId -and $run.FinishedUtc -and $run.Destinations.Count -eq 2) 'Expected a completed backup with two deliveries.'
    Assert-Condition (@($run.Destinations | Where-Object { !$_.Record -or $_.Error }).Count -eq 0) 'A destination failed.'
    return $run
}

$phase = 'install baseline'
$share = $null
try {
    Install-PublishedAgent $env:PREVIOUS_VERSION
    $phase = 'seed legacy catalog'
    $source = (New-Item -ItemType Directory (Join-Path $work 'source')).FullName
    $local = (New-Item -ItemType Directory (Join-Path $work 'local')).FullName
    $network = (New-Item -ItemType Directory (Join-Path $work 'network')).FullName
    $baseFile = Join-Path $source '1Cv8.1CD'
    $shareName = 'SPBackupRetention_' + [guid]::NewGuid().ToString('N')
    $share = New-SmbShare -Name $shareName -Path $network -FullAccess ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -CachingMode None
    $unc = "\\$env:COMPUTERNAME\$shareName"
    $jobId = [guid]::NewGuid().ToString()
    New-Item -ItemType Directory -Force $profile | Out-Null
    $jobPath = Join-Path $profile 'jobs.json'
    @(@{Id=$jobId; Name='ServerPro fixture'; Kind='OneCFile'; Source=$source; OneCMethod='FileArchive'; Enabled=$true;
        ScheduleKind='Daily'; DailyAt='04:35:00'; DestinationDirectory=$local; KeepLast=2;
        AdditionalDestinations=@(@{StorageKind='NetworkShare'; DestinationDirectory=$unc; KeepLast=2})}) |
        ConvertTo-Json -Depth 8 -AsArray | Set-Content -LiteralPath $jobPath
    $null = New-TestBackup 'first legacy backup'
    $oldest = @(Read-Rows 'copies.json')
    Start-Sleep -Seconds 2
    $null = New-TestBackup 'second legacy backup'
    $legacy = @(Read-Rows 'copies.json')
    Assert-Condition ($oldest.Count -eq 2 -and $legacy.Count -eq 4) 'Unexpected baseline catalog size.'
    $survivors = @($legacy | Where-Object Id -NotIn $oldest.Id)
    foreach ($record in $legacy) { $record.Remove('DatabaseIdentity') }
    $catalogPath = Join-Path $profile 'copies.json'
    $legacy | ConvertTo-Json -Depth 50 -AsArray | Set-Content -LiteralPath $catalogPath
    $marker = Join-Path $local 'unregistered.txt'
    Set-Content -LiteralPath $marker -Value 'must survive retention'
    $savedFiles = @{}
    foreach ($name in 'jobs.json','runs.json','copies.json') {
        $savedFiles[$name] = (Get-FileHash -LiteralPath (Join-Path $profile $name)).Hash
    }

    $phase = 'upgrade and preserve profile'
    Install-PublishedAgent $env:EXPECTED_VERSION
    foreach ($name in $savedFiles.Keys) {
        Assert-Condition ((Get-FileHash -LiteralPath (Join-Path $profile $name)).Hash -eq $savedFiles[$name]) "Upgrade changed $name."
    }

    $phase = 'verify retention after delivery'
    $new = New-TestBackup 'new backup after upgrade'
    Assert-Condition (!$new.Warnings -or $new.Warnings.Count -eq 0) 'The upgraded job produced warnings.'
    $current = @(Read-Rows 'copies.json')
    Assert-Condition ($current.Count -eq 4 -and @(Read-Rows 'runs.json').Count -eq 3) 'Unexpected retention count or missing history.'
    foreach ($record in $oldest) {
        Assert-Condition ($record.Id -notin $current.Id -and !(Test-Path -LiteralPath $record.Backup.Location)) 'A superseded legacy copy survived.'
    }
    foreach ($record in $survivors) {
        Assert-Condition ($record.Id -in $current.Id -and (Get-FileHash -LiteralPath $record.Backup.Location).Hash -eq $record.Backup.Sha256) 'A retained legacy copy changed.'
    }
    foreach ($destination in $new.Destinations) {
        $backup = $destination.Record.Backup
        Assert-Condition ((Get-FileHash -LiteralPath $backup.Location).Hash -eq $backup.Sha256) 'New backup SHA-256 mismatch.'
        $zip = [IO.Compression.ZipFile]::OpenRead($backup.Location)
        try {
            $inputStream = $zip.GetEntry('1Cv8.1CD').Open()
            try { $restoredHash = (Get-FileHash -InputStream $inputStream).Hash }
            finally { $inputStream.Dispose() }
            Assert-Condition ($restoredHash -eq (Get-FileHash -LiteralPath $baseFile).Hash) 'Restored bytes differ.'
        }
        finally { $zip.Dispose() }
    }
    Assert-Condition ((Get-Content -LiteralPath $marker) -eq 'must survive retention') 'An unregistered file changed.'
    @{ success=$true; baseline=$env:PREVIOUS_VERSION; installed=$env:EXPECTED_VERSION; removed=2; retainedLegacy=2;
        destinations=@('local','SMB'); verifiedRestores=2; historyPreserved=$true; schedulePreserved=$true; warnings=0 } |
        ConvertTo-Json | Set-Content (Join-Path $out 'result.json')
}
catch {
    @{success=$false; phase=$phase; error=$_.Exception.Message} | ConvertTo-Json | Set-Content (Join-Path $out 'result.json')
    throw
}
finally {
    if ($share) { Remove-SmbShare -Name $share.Name -Force }
}
