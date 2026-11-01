param([switch]$Install)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$metadataUrl = 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json'
$metadata = Invoke-RestMethod -Uri $metadataUrl
$release = $metadata.releases | Where-Object { $_.'release-version' -eq $metadata.'latest-release' } | Select-Object -First 1
if ([version]$release.'release-version' -lt [version]'10.0.14') { throw 'The release does not meet the production minimum.' }
if (-not [Environment]::Is64BitOperatingSystem) { throw 'This script requires Windows x64.' }
$runtimeDirectory = Join-Path $PSScriptRoot '../artifacts/runtime-update'
New-Item -ItemType Directory -Path $runtimeDirectory -Force | Out-Null
$packages = @($release.runtime.files) + @($release.'aspnetcore-runtime'.files) |
    Where-Object { $_.rid -eq 'win-x64' -and $_.url.EndsWith('.exe') }
if (@($packages).Count -ne 2) { throw 'Expected both .NET and ASP.NET Core runtime installers.' }

$installers = foreach ($package in $packages) {
    $uri = [uri]$package.url
    if ($uri.Scheme -ne 'https' -or $uri.Host -ne 'builds.dotnet.microsoft.com') { throw 'Unexpected download host.' }
    $file = Join-Path $runtimeDirectory ([IO.Path]::GetFileName($uri.AbsolutePath))
    if (-not (Test-Path -LiteralPath $file)) { Invoke-WebRequest -Uri $uri -OutFile $file -UseBasicParsing }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA512).Hash -ne $package.hash) { throw 'Installer SHA-512 mismatch.' }
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation,') {
        throw 'Installer must have a valid Microsoft Authenticode signature.'
    }
    Write-Host ('Verified: ' + [IO.Path]::GetFileName($file))
    $file
}

if ($Install) {
    foreach ($file in $installers) {
        # Quiet installation does not reboot the machine or open a helper window.
        $process = Start-Process -FilePath $file -ArgumentList '/install', '/quiet', '/norestart' -WindowStyle Hidden -Wait -PassThru
        if ($process.ExitCode -notin @(0, 3010)) { throw ('Runtime installation failed: ' + $process.ExitCode) }
        if ($process.ExitCode -eq 3010) { Write-Warning 'Windows requests a restart; no restart was performed.' }
    }
    & dotnet --list-runtimes
} else {
    Write-Host ('Prepared runtime ' + $release.'release-version' + '. Run with -Install to install the verified packages.')
}
