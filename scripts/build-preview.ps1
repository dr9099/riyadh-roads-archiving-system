param([switch]$Publish)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent $PSScriptRoot
Push-Location $workspace
try {
    $env:MSBuildEnableWorkloadResolver = 'false'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    # Retained as a compatibility entry point. Publishing now requires real deployment configuration.
    $project = Join-Path $workspace 'src\Riyadh.Archive.Desktop\Riyadh.Archive.Desktop.csproj'
    if ($Publish) {
        throw 'Use scripts/Publish-Release.ps1 with the configured client-config.json. The old preview publisher is retired.'
    } else {
        & (Join-Path $workspace '.tools/dotnet/dotnet.exe') build $project --disable-build-servers -m:1
    }
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
} finally { Pop-Location }
