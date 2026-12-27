$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$IsWindows) {
    throw 'The SMB restore test requires an isolated GitHub-hosted Windows runner.'
}
$id = [guid]::NewGuid().ToString('N')
$name = 'spbr' + $id.Substring(0, 10)
$share = "SPBackupRead_$id"
$root = Join-Path $env:RUNNER_TEMP $share
$user = $null
$owned = $null
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $env:SP_TEST_SHARE_PASSWORD = 'Sp!7-' + [guid]::NewGuid().ToString('N')
    $secret = ConvertTo-SecureString $env:SP_TEST_SHARE_PASSWORD -AsPlainText -Force
    $user = New-LocalUser -Name $name -Password $secret -Description "SP Backup restore $id"
    $env:SP_TEST_SHARE_USER = "$env:COMPUTERNAME\$name"
    icacls $root /grant "${env:SP_TEST_SHARE_USER}:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE) { throw 'Failed to grant fixture read access.' }
    $owned = New-SmbShare -Name $share -Path $root -ReadAccess $env:SP_TEST_SHARE_USER -CachingMode None
    $env:SP_TEST_SHARE_PATH = "\\$env:COMPUTERNAME\$share"
    $env:SP_TEST_SHARE_BACKING = $root
    dotnet test tests/SPBackup.Core.Tests --no-build --no-restore --filter 'FullyQualifiedName~RestoresOneCWithSeparateShareLogin' --logger 'trx;LogFileName=restore-smb.trx' --results-directory artifacts/native-smb
    if ($LASTEXITCODE) { throw 'The SMB restore test failed.' }
} finally {
    $env:SP_TEST_SHARE_PASSWORD = $null
    if ($owned) { $owned | Remove-SmbShare -Force -Confirm:$false }
    if ($user) { Remove-LocalUser -SID $user.SID }
    Remove-Item -LiteralPath $root -Recurse -Force
}
