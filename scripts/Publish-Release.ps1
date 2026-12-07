param([Parameter(Mandatory=$true)][string]$ClientConfig,[string]$OutputDirectory='.artifacts/release-win-x64',[string]$CertificateThumbprint='')
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(-not $CertificateThumbprint){throw 'Production packaging requires the company code-signing certificate. Use a separate candidate publish directory for unsigned verification builds.'}
$config=Get-Content -LiteralPath $ClientConfig -Raw | ConvertFrom-Json
$uri=[Uri]$config.ServerBaseUri
if($uri.Scheme -ne 'https' -or $uri.IsLoopback -or $uri.Host.EndsWith('.invalid')){throw 'Release requires the actual HTTPS server address.'}
$ec=[Security.Cryptography.ECDsa]::Create();$consumed=0
try{$ec.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($config.LeasePublicKey),[ref]$consumed)}finally{$ec.Dispose()}
$dotnet=Join-Path $root '.tools/dotnet/dotnet.exe'
$env:MSBuildEnableWorkloadResolver='false'
& $dotnet build (Join-Path $root 'tests/Riyadh.Archive.Tests') -c Release --disable-build-servers -m:1
if($LASTEXITCODE -ne 0){throw 'Test build failed.'}
& $dotnet (Join-Path $root 'tests/Riyadh.Archive.Tests/bin/Release/net10.0/Riyadh.Archive.Tests.dll')
if($LASTEXITCODE -ne 0){throw 'Storage tests failed.'}
& $dotnet build (Join-Path $root 'tests/Riyadh.Archive.Desktop.Tests') -c Release --disable-build-servers -m:1
if($LASTEXITCODE -ne 0){throw 'Desktop test build failed.'}
& $dotnet (Join-Path $root 'tests/Riyadh.Archive.Desktop.Tests/bin/Release/net10.0-windows/Riyadh.Archive.Desktop.Tests.dll')
if($LASTEXITCODE -ne 0){throw 'Desktop capture tests failed.'}
& (Join-Path $PSScriptRoot 'Test-DependencyAudit.ps1')
$output=[IO.Path]::GetFullPath($OutputDirectory)
& $dotnet publish (Join-Path $root 'src/Riyadh.Archive.Desktop') -c Release -r win-x64 --self-contained true --disable-build-servers -m:1 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o $output
if($LASTEXITCODE -ne 0){throw 'Publish failed.'}
& $dotnet (Join-Path $root 'tests/Riyadh.Archive.Desktop.Tests/bin/Release/net10.0-windows/Riyadh.Archive.Desktop.Tests.dll') --verify-worker (Join-Path $output 'RiyadhArchive.exe')
if($LASTEXITCODE -ne 0){throw 'Published scanning worker startup verification failed.'}
Copy-Item -LiteralPath $ClientConfig -Destination (Join-Path $output 'client-config.json')
if($CertificateThumbprint){
    $certificate=Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
    $result=Set-AuthenticodeSignature -LiteralPath (Join-Path $output 'RiyadhArchive.exe') -Certificate $certificate -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com'
    if($result.Status -ne 'Valid'){throw 'Executable signature could not be verified.'}
}
$archive=Join-Path (Split-Path $output -Parent) 'RiyadhRoadsArchive-Windows.zip'
Compress-Archive -LiteralPath (Join-Path $output 'RiyadhArchive.exe'),(Join-Path $output 'client-config.json'),(Join-Path $output 'ThirdPartyNotices.txt') -DestinationPath $archive -Force
Get-FileHash -LiteralPath $archive -Algorithm SHA256 | Select-Object Hash,Path
if(-not $CertificateThumbprint){Write-Warning 'The binary is not code-signed. Configure the company signing certificate before distribution.'}
