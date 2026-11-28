param(
    [string]$SourceDirectory = (Join-Path $PSScriptRoot '..\vcam_net_upstream\VCamNetSampleSourceAOT\bin\x64\Release\net10.0-windows10.0.22621.0\win-x64\publish')
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-SourceDirectory', "`"$SourceDirectory`"")
    Start-Process powershell.exe -Verb RunAs -ArgumentList $arguments -Wait
    exit $LASTEXITCODE
}

$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
$sourceDll = Join-Path $source 'VCamNetSampleSourceAOT.dll'
if (-not (Test-Path -LiteralPath $sourceDll)) { throw "Virtual camera DLL not found: $sourceDll" }

$installRoot = Join-Path $env:ProgramFiles 'Ant Mobile Camera\Virtual Camera'
New-Item -ItemType Directory -Path $installRoot -Force | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $installRoot -Recurse -Force

$frameRoot = Join-Path $env:ProgramData 'Ant Mobile Camera'
New-Item -ItemType Directory -Path $frameRoot -Force | Out-Null
& icacls.exe $frameRoot /grant '*S-1-5-19:(OI)(CI)(RX)' '*S-1-5-32-545:(OI)(CI)(M)' /T /C | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Failed to configure shared-frame permissions: $LASTEXITCODE" }

$installedDll = Join-Path $installRoot 'VCamNetSampleSourceAOT.dll'
& "$env:SystemRoot\System32\regsvr32.exe" /s $installedDll
if ($LASTEXITCODE -ne 0) { throw "regsvr32 failed: $LASTEXITCODE" }

Write-Host 'Ant Mobile Camera virtual source installed.' -ForegroundColor Green
