param([string]$OutputDirectory='.artifacts/dependency-audit')
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$dotnet=Join-Path $root '.tools/dotnet/dotnet.exe'
$output=[IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) | Out-Null
foreach($project in @('Riyadh.Archive.Desktop','Riyadh.Archive.Server')) {
    & $dotnet restore (Join-Path $root "src/$project") --force-evaluate -p:NuGetAudit=true -p:NuGetAuditMode=all
    if($LASTEXITCODE -ne 0){throw "Restore and audit failed for $project."}
    $arguments=@('list',(Join-Path $root "src/$project"),'package','--vulnerable','--include-transitive','--format','json','--no-restore')
    $raw=& $dotnet @arguments
    if($LASTEXITCODE -ne 0){throw "Dependency audit failed for $project. Do not treat an unavailable audit source as a clean result."}
    $text=$raw -join [Environment]::NewLine
    $report=$text | ConvertFrom-Json
    $text | Set-Content -LiteralPath (Join-Path $output "$project.json") -Encoding utf8
    if($report.logs){throw "Audit reported messages for $project. Review the saved report before release."}
    if(-not $report.sources -or -not $report.projects){throw "Incomplete audit report for $project."}
    foreach($entry in $report.projects){foreach($framework in $entry.frameworks){
        foreach($package in @($framework.topLevelPackages)+@($framework.transitivePackages)){
            if($package -and $package.vulnerabilities){throw "Vulnerable package detected in $project. See the saved report."}
        }
    }}
}
Write-Output 'Connected dependency audit completed without reported known package vulnerabilities. This is not a full security assessment.'
