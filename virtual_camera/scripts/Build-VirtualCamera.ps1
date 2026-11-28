param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\vcam_net_upstream\VCamNetSampleSourceAOT\VCamNetSampleSourceAOT.csproj'
dotnet publish $project -c $Configuration -r win-x64 -p:Platform=x64
if ($LASTEXITCODE -ne 0) { throw "Virtual camera publish failed: $LASTEXITCODE" }

$output = Join-Path (Split-Path $project -Parent) "bin\x64\$Configuration\net10.0-windows10.0.22621.0\win-x64\publish"
Write-Host "Virtual camera output: $output"
