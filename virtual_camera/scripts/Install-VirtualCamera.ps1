param(
    [string]$SourceDirectory = (Join-Path $PSScriptRoot '..\vcam_net_upstream\VCamNetSampleSourceAOT\bin\x64\Release\net10.0-windows10.0.22621.0\win-x64\publish'),
    [string]$ErrorLogPath
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $SourceDirectory = (Resolve-Path -LiteralPath $SourceDirectory).Path
    $ErrorLogPath = Join-Path $env:TEMP ('AntCamera-install-' + [Guid]::NewGuid().ToString('N') + '.log')
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-SourceDirectory', "`"$SourceDirectory`"", '-ErrorLogPath', "`"$ErrorLogPath`"")
    $elevated = Start-Process powershell.exe -Verb RunAs -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($elevated.ExitCode -ne 0) {
        $detail = if (Test-Path -LiteralPath $ErrorLogPath) { Get-Content -LiteralPath $ErrorLogPath -Raw } else { 'No error log was written. The elevated process may not have started.' }
        throw "Virtual camera install failed (exit $($elevated.ExitCode)). Log: $ErrorLogPath`n$detail"
    }
    return
}

try {
$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
$sourceDll = Join-Path $source 'VCamNetSampleSourceAOT.dll'
if (-not (Test-Path -LiteralPath $sourceDll)) { throw "Virtual camera DLL not found: $sourceDll" }

$installRoot = Join-Path $env:ProgramFiles 'Ant Mobile Camera\Virtual Camera'
New-Item -ItemType Directory -Path $installRoot -Force | Out-Null
# Never overwrite a DLL mapped by the Windows camera host. Register a fresh
# version directory; existing sessions can finish using the previous binary.
$version = (Get-FileHash -LiteralPath $sourceDll).Hash.Substring(0,16)
$payloadRoot = Join-Path $installRoot ('versions\' + $version + '-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $payloadRoot -Recurse -Force

$frameRoot = Join-Path $env:ProgramData 'Ant Mobile Camera'
New-Item -ItemType Directory -Path $frameRoot -Force | Out-Null
& icacls.exe $frameRoot /grant '*S-1-5-19:(OI)(CI)(RX)' '*S-1-5-32-545:(OI)(CI)(M)' /T /C | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Failed to configure shared-frame permissions: $LASTEXITCODE" }

$installedDll = Join-Path $payloadRoot 'VCamNetSampleSourceAOT.dll'
# regsvr32.exe is a GUI subsystem binary. Calling it with the call operator
# does not wait for it and leaves $LASTEXITCODE unset, so its real exit code
# is read with Start-Process instead.
$process = Start-Process -FilePath "$env:SystemRoot\System32\regsvr32.exe" `
    -ArgumentList @('/s', "`"$installedDll`"") -Wait -PassThru -NoNewWindow
if ($process.ExitCode -ne 0) { throw "regsvr32 failed: $($process.ExitCode)" }

# The device is registered when its registry key is there. The exit code
# alone is not enough, because regsvr32 also reports a non zero code for a
# DLL it cannot load.
$clsidKey = 'HKLM:\SOFTWARE\Classes\CLSID\{570b1532-4fcb-472f-ae37-b5daf86abfd4}\InprocServer32'
if (-not (Test-Path -LiteralPath $clsidKey)) { throw 'regsvr32 did not register the media source.' }
$registeredDll = (Get-Item -LiteralPath $clsidKey).GetValue('')
if ($registeredDll -ne $installedDll) { throw "Unexpected registered DLL: $registeredDll" }
if ((Get-FileHash -LiteralPath $installedDll).Hash -ne (Get-FileHash -LiteralPath $sourceDll).Hash) {
    throw 'Installed DLL hash mismatch.'
}

Write-Host 'Ant Mobile Camera virtual source installed.' -ForegroundColor Green
} catch {
    if ($ErrorLogPath) {
        ($_ | Out-String) + [Environment]::NewLine + $_.ScriptStackTrace |
            Set-Content -LiteralPath $ErrorLogPath -Encoding UTF8
    }
    throw
}
