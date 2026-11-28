$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"") -Wait
    exit $LASTEXITCODE
}

$installRoot = Join-Path $env:ProgramFiles 'Ant Mobile Camera\Virtual Camera'
$installedDll = Join-Path $installRoot 'VCamNetSampleSourceAOT.dll'
if (Test-Path -LiteralPath $installedDll) {
    & "$env:SystemRoot\System32\regsvr32.exe" /u /s $installedDll
    if ($LASTEXITCODE -ne 0) { throw "regsvr32 uninstall failed: $LASTEXITCODE" }
}
if (Test-Path -LiteralPath $installRoot) {
    $resolved = (Resolve-Path -LiteralPath $installRoot).Path
    $expected = [IO.Path]::GetFullPath((Join-Path $env:ProgramFiles 'Ant Mobile Camera\Virtual Camera'))
    if ($resolved -ne $expected) { throw "Refusing unexpected uninstall path: $resolved" }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
Write-Host 'Ant Mobile Camera virtual source uninstalled.' -ForegroundColor Green
