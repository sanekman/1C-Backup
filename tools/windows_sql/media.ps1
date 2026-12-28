function Invoke-OwnedTool([string]$Executable, [string[]]$Arguments, [int]$TimeoutSeconds) {
    $process = Start-Process -FilePath $Executable -ArgumentList $Arguments -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $private 'tool-output.txt') -RedirectStandardError (Join-Path $private 'tool-error.txt')
    try {
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) { $process.Kill(); throw 'Owned SQL setup operation timed out.' }
        if ($process.ExitCode -notin @(0,3010)) { throw "Owned SQL setup failed: exit $($process.ExitCode). Private setup logs remain on this disposable runner." }
    } finally { $process.Dispose() }
}
function Assert-MicrosoftSignature([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
        throw 'SQL installation media does not have a valid Microsoft signature.'
    }
}
function Get-ExpressMedia {
    $url = 'https://go.microsoft.com/fwlink/p/?linkid=2216019&clcid=0x409&culture=en-us&country=us'
    $bootstrap = Join-Path $private 'sql-bootstrap.exe'
    Invoke-WebRequest -Uri $url -OutFile $bootstrap
    Assert-MicrosoftSignature $bootstrap
    $media = Join-Path $private 'media'; New-Item -ItemType Directory -Path $media | Out-Null
    $phase = 'download-full-engine'
    Invoke-OwnedTool $bootstrap @('/Action=Download','/MediaType=Core',('/MediaPath="' + $media + '"'),'/Quiet') 900
    $packages = @(Get-ChildItem -LiteralPath $media -Recurse -Filter 'SQLEXPR*.exe')
    if ($packages.Count -ne 1) { throw 'Expected exactly one full SQL Express engine installer.' }
    $package = $packages[0].FullName; Assert-MicrosoftSignature $package
    $provenance = @{ bootstrapUrl = $url; bootstrapSha256 = (Get-FileHash $bootstrap -Algorithm SHA256).Hash;
        mediaSha256 = (Get-FileHash $package -Algorithm SHA256).Hash; microsoftSignatureVerified = $true }
    $provenance.package = $package
    return $provenance
}
