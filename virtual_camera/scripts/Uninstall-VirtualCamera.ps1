$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $process = Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"") -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "Virtual camera uninstall failed: $($process.ExitCode)" }
    return
}

# regsvr32.exe is a GUI subsystem binary. Calling it with the call operator
# does not wait for it and leaves $LASTEXITCODE unset, so its real exit code
# is read with Start-Process instead.
function Invoke-RegSvr32 {
    param([string]$Arguments)
    $process = Start-Process -FilePath "$env:SystemRoot\System32\regsvr32.exe" `
        -ArgumentList $Arguments -Wait -PassThru -NoNewWindow
    return $process.ExitCode
}

$clsidKey = 'HKLM:\SOFTWARE\Classes\CLSID\{570b1532-4fcb-472f-ae37-b5daf86abfd4}\InprocServer32'
$installRoot = Join-Path $env:ProgramFiles 'Ant Mobile Camera\Virtual Camera'
$installedDll = Join-Path $installRoot 'VCamNetSampleSourceAOT.dll'
if (Test-Path -LiteralPath $clsidKey) {
    $registeredDll = (Get-Item -LiteralPath $clsidKey).GetValue('')
    $expectedPrefix = [IO.Path]::GetFullPath($installRoot).TrimEnd('\') + '\'
    if (-not $registeredDll -or -not [IO.Path]::GetFullPath($registeredDll).StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing unexpected registered DLL: $registeredDll"
    }
    $installedDll = $registeredDll
}

if (Test-Path -LiteralPath $installedDll) {
    # The media source can be hosted inside a running AntCamera.exe, which
    # keeps this DLL mapped. Unregistering still works while it is loaded.
    $exitCode = Invoke-RegSvr32 -Arguments @('/u', '/s', "`"$installedDll`"")

    # The device is gone when its registry key is gone. regsvr32 also
    # reports a non zero exit code for a DLL that was not registered in the
    # first place, so the registry is the result that counts.
    if (Test-Path -LiteralPath $clsidKey) {
        throw "regsvr32 uninstall failed: $exitCode"
    }
}

if (Test-Path -LiteralPath $installRoot) {
    $resolved = (Resolve-Path -LiteralPath $installRoot).Path
    $expected = [IO.Path]::GetFullPath((Join-Path $env:ProgramFiles 'Ant Mobile Camera\Virtual Camera'))
    if ($resolved -ne $expected) { throw "Refusing unexpected uninstall path: $resolved" }

    $removed = $false
    for ($attempt = 1; $attempt -le 5 -and -not $removed; $attempt++) {
        try {
            Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction Stop
            $removed = $true
        }
        catch {
            if ($attempt -eq 5) { break }
            Start-Sleep -Milliseconds 500
        }
    }

    if (-not $removed) {
        # A running AntCamera.exe hosts the media source in-process, so this
        # DLL stays mapped and cannot be deleted until that process exits.
        # The device is unregistered at this point; only the leftover files
        # remain. Schedule their removal for the next start, where no
        # process can hold them.
        $pending = Join-Path $env:ProgramData 'Ant Mobile Camera\pending-uninstall.txt'
        New-Item -ItemType Directory -Path (Split-Path -Parent $pending) -Force | Out-Null
        Set-Content -LiteralPath $pending -Value $resolved -Encoding UTF8

        # A RunOnce entry runs with the rights of the logged on user, which
        # is not enough to delete from Program Files. A scheduled task with
        # the highest privileges is used instead, and it removes itself
        # after it has done the work.
        $cleanupScript = Join-Path $env:ProgramData 'Ant Mobile Camera\cleanup-virtual-camera.ps1'
        $cleanupBody = @"
`$clsidKey = '$clsidKey'
`$target = '$resolved'
# Only remove the files if the media source is still unregistered. If the
# user reinstalls before the next start, the fresh files have to survive.
if (-not (Test-Path -LiteralPath `$clsidKey)) {
    Remove-Item -LiteralPath `$target -Recurse -Force -ErrorAction SilentlyContinue
}
Remove-Item -LiteralPath '$cleanupScript' -Force -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName 'AntMobileCameraVirtualCameraCleanup' -Confirm:`$false -ErrorAction SilentlyContinue
"@
        Set-Content -LiteralPath $cleanupScript -Value $cleanupBody -Encoding UTF8

        $taskName = 'AntMobileCameraVirtualCameraCleanup'
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        $action = New-ScheduledTaskAction -Execute 'powershell.exe' `
            -Argument "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$cleanupScript`""
        $trigger = New-ScheduledTaskTrigger -AtStartup
        $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -RunLevel Highest
        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger `
            -Principal $principal -Force | Out-Null

        Write-Host 'Ant Mobile Camera virtual source unregistered.' -ForegroundColor Yellow
        Write-Host 'The AntCamera app is still running and holds the media source file.' -ForegroundColor Yellow
        Write-Host 'The remaining files will be removed automatically the next time Windows starts.' -ForegroundColor Yellow
        exit 0
    }
}

$pending = Join-Path $env:ProgramData 'Ant Mobile Camera\pending-uninstall.txt'
if (Test-Path -LiteralPath $pending) { Remove-Item -LiteralPath $pending -Force -ErrorAction SilentlyContinue }
Write-Host 'Ant Mobile Camera virtual source uninstalled.' -ForegroundColor Green
