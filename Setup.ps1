<#
.SYNOPSIS
    Setup for PS VR2 Watch (service PSVR2Watch + tray agent PSVR2Agent):
    install, repair or uninstall.

.DESCRIPTION
    Easiest way to run it: double-click Setup.cmd.
    If PS VR2 Watch is not installed yet, it gets installed. If it is already
    installed, a menu appears: Repair / Uninstall.

    Install / Repair:
    1. Compiles the sources in .\src with the C# compiler built into Windows
       (.NET Framework 4.x, no SDK needed) into C:\Program Files\PSVR2Watch
    2. Creates C:\ProgramData\PSVR2Watch\config.ini (if it does not exist yet);
       headset detection uses the fixed USB ID USB\VID_054C&PID_0CDE
    3. Creates the Windows service PSVR2Watch (automatic start, restart on failure) and starts it
    4. Adds the agent to autostart (HKLM\...\Run) and starts it without admin rights

    Changes to the system (all reverted by Setup -> Uninstall):
      - folder C:\Program Files\PSVR2Watch
      - folder C:\ProgramData\PSVR2Watch (configuration, logs)
      - service PSVR2Watch
      - registry value HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\PSVR2Agent

.PARAMETER Action
    Auto (default: menu if already installed), Install, Repair, Uninstall.

.PARAMETER RemoveData
    Uninstall only: also delete configuration and logs in C:\ProgramData\PSVR2Watch
    without asking.

.EXAMPLE
    Double-click Setup.cmd
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Setup.ps1 -Action Uninstall -RemoveData
#>

[CmdletBinding()]
param(
    [ValidateSet('Auto', 'Install', 'Repair', 'Uninstall')]
    [string]$Action = 'Auto',
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------
# Admin rights: restart itself elevated via UAC if needed
# ---------------------------------------------------------------------------
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Admin rights required - restarting with a Windows prompt (UAC) ...'
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"{0}"' -f $PSCommandPath))
    $argList += @('-Action', $Action)
    if ($RemoveData) { $argList += '-RemoveData' }
    Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList $argList
    exit
}

$ServiceName = 'PSVR2Watch'
$InstallDir  = Join-Path $env:ProgramFiles 'PSVR2Watch'
$DataDir     = Join-Path $env:ProgramData 'PSVR2Watch'
$ConfigFile  = Join-Path $DataDir 'config.ini'
$SrcDir      = Join-Path $PSScriptRoot 'src'
$Csc         = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$RunKey      = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'

function Step([string]$text) { Write-Host ''; Write-Host "== $text" -ForegroundColor Cyan }
function Fail([string]$text) {
    Write-Host "ERROR: $text" -ForegroundColor Red
    Read-Host 'Press Enter to close' | Out-Null
    exit 1
}

function Stop-Running {
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
        Write-Host 'Service stopped'
    }
    Get-Process -Name 'PSVR2Agent' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 1
}

function Invoke-Uninstall {
    Step 'Uninstall'
    $deleteData = [bool]$RemoveData
    if (-not $RemoveData -and (Test-Path -LiteralPath $DataDir)) {
        $answer = Read-Host "Also delete settings and logs in $DataDir? (y/N)"
        # "j"/"ja" (German yes) still accepted
        $deleteData = ($answer -match '^(j|ja|y|yes)$')
    }
    Stop-Running
    if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
        & sc.exe delete $ServiceName | Out-Null
        Write-Host 'Service removed'
    }
    Remove-ItemProperty -LiteralPath $RunKey -Name 'PSVR2Agent' -ErrorAction SilentlyContinue
    Write-Host 'Autostart entry removed'
    if (Test-Path -LiteralPath $InstallDir) {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
        Write-Host "Program folder removed: $InstallDir"
    }
    if ($deleteData) {
        if (Test-Path -LiteralPath $DataDir) { Remove-Item -LiteralPath $DataDir -Recurse -Force }
        Write-Host "Settings and logs removed: $DataDir"
    } else {
        Write-Host "Settings and logs are kept in $DataDir"
    }
    Write-Host ''
    Write-Host 'PS VR2 Watch has been uninstalled.' -ForegroundColor Green
}

try {
    # -----------------------------------------------------------------------
    # Detect an existing installation and show the menu
    # -----------------------------------------------------------------------
    $installed = [bool](Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)
    if (-not $installed) { $installed = Test-Path -LiteralPath (Join-Path $InstallDir 'PSVR2Watch.exe') }

    if ($Action -eq 'Auto') {
        if (-not $installed) {
            $Action = 'Install'
        } else {
            $exeInfo = Get-Item -LiteralPath (Join-Path $InstallDir 'PSVR2Watch.exe') -ErrorAction SilentlyContinue
            Write-Host ''
            Write-Host 'PS VR2 Watch is already installed.' -ForegroundColor Cyan
            if ($exeInfo) { Write-Host ("   installed on {0:yyyy-MM-dd HH:mm}" -f $exeInfo.LastWriteTime) }
            Write-Host ''
            Write-Host '   [1] Repair      - set up again, settings are kept'
            Write-Host '   [2] Uninstall'
            Write-Host '   [3] Cancel'
            Write-Host ''
            switch (Read-Host 'Choice (1-3)') {
                '1'     { $Action = 'Repair' }
                '2'     { $Action = 'Uninstall' }
                default { Write-Host 'Cancelled, nothing changed.'; exit 0 }
            }
        }
    }

    if ($Action -eq 'Uninstall') {
        Invoke-Uninstall
        Read-Host 'Press Enter to close' | Out-Null
        exit 0
    }

    Write-Host ''
    Write-Host ("Action: {0}" -f $Action) -ForegroundColor Cyan

    # -----------------------------------------------------------------------
    Step 'Checking prerequisites'
    foreach ($f in 'Common.cs', 'WatchService.cs', 'Agent.cs') {
        if (-not (Test-Path -LiteralPath (Join-Path $SrcDir $f))) { Fail "Source file missing: src\$f" }
    }
    if (-not (Test-Path -LiteralPath $Csc)) { Fail "C# compiler not found: $Csc (.NET Framework 4.x missing?)" }
    Write-Host 'OK'

    # -----------------------------------------------------------------------
    Step 'Stopping running version (if any)'
    Stop-Running

    # -----------------------------------------------------------------------
    Step "Compiling to $InstallDir"
    $null = New-Item -ItemType Directory -Path $InstallDir -Force
    $common = Join-Path $SrcDir 'Common.cs'

    $out = & $Csc /nologo /optimize+ /target:exe "/out:$InstallDir\PSVR2Watch.exe" `
        /r:System.ServiceProcess.dll /r:System.Management.dll /r:System.Core.dll `
        $common (Join-Path $SrcDir 'WatchService.cs') 2>&1
    if ($LASTEXITCODE -ne 0) { $out | Write-Host; Fail 'Could not compile the service' }

    $out = & $Csc /nologo /optimize+ /target:winexe "/out:$InstallDir\PSVR2Agent.exe" `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll `
        $common (Join-Path $SrcDir 'Agent.cs') 2>&1
    if ($LASTEXITCODE -ne 0) { $out | Write-Host; Fail 'Could not compile the agent' }
    Write-Host 'PSVR2Watch.exe and PSVR2Agent.exe created'

    # -----------------------------------------------------------------------
    Step "Data folder $DataDir"
    $null = New-Item -ItemType Directory -Path (Join-Path $DataDir 'logs') -Force
    Write-Host 'OK'

    # -----------------------------------------------------------------------
    Step 'Configuration'
    if (Test-Path -LiteralPath $ConfigFile) {
        Write-Host "Existing configuration is kept: $ConfigFile"
    } else {
        $lines = @(
            '# PS VR2 Watch - configuration'
            ('# created {0} by Setup.ps1' -f (Get-Date -Format 'yyyy-MM-dd HH:mm'))
            '# Changes take effect after restarting the service or Setup -> Repair'
            ''
            '# Fixed USB ID of the PS VR2 headset (Sony 054C, product 0CDE)'
            'match=USB\VID_054C&PID_0CDE'
            ''
            '# pollSeconds is only used if Windows delivers no device events; debounce times in seconds'
            'pollSeconds=3'
            'onDebounceSeconds=3'
            'offDebounceSeconds=5'
            ''
            '# Delay after switching the headset on before SteamVR is started'
            'startDelaySeconds=8'
            '# After this many seconds, check whether SteamVR is running (otherwise 1 more attempt)'
            'startVerifySeconds=60'
            ''
            '# Close SteamVR when the headset stays switched off'
            'stopSteamVrOnOff=true'
            'stopDelaySeconds=30'
            ''
            '# Start the PS VR2 App together with SteamVR'
            'startPsvr2App=false'
        )
        Set-Content -LiteralPath $ConfigFile -Value $lines -Encoding UTF8
        Write-Host "Configuration written: $ConfigFile"
    }

    # -----------------------------------------------------------------------
    Step 'Setting up the service'
    $exe = '"{0}"' -f (Join-Path $InstallDir 'PSVR2Watch.exe')
    if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        $null = New-Service -Name $ServiceName -BinaryPathName $exe -DisplayName 'PS VR2 Watch' `
            -Description 'Detects the PS VR2 headset and notifies the agent, which starts SteamVR.' `
            -StartupType Automatic
        Write-Host 'Service created'
    } else {
        # set the path directly in the registry (sc.exe loses the quotes in PowerShell 5.1)
        Set-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName" -Name 'ImagePath' -Value $exe
        Set-Service -Name $ServiceName -StartupType Automatic
        Write-Host 'Service updated'
    }
    # on a crash restart after 5 s, 5 s, 60 s; reset the failure counter after 1 day
    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null
    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(20))
    Write-Host 'Service is running'

    # -----------------------------------------------------------------------
    Step 'Adding the agent to autostart and starting it'
    $agent = Join-Path $InstallDir 'PSVR2Agent.exe'
    Set-ItemProperty -LiteralPath $RunKey -Name 'PSVR2Agent' -Value ('"{0}"' -f $agent)
    # start via explorer.exe so the agent runs WITHOUT admin rights (otherwise Steam would start as admin)
    Start-Process -FilePath (Join-Path $env:WINDIR 'explorer.exe') -ArgumentList ('"{0}"' -f $agent)
    Start-Sleep -Seconds 4

    # -----------------------------------------------------------------------
    Step 'Self-test'
    $ok = $true
    if ((Get-Service -Name $ServiceName).Status -eq 'Running') { Write-Host '[OK]   Service is running' -ForegroundColor Green }
    else { Write-Host '[FAIL] Service is not running' -ForegroundColor Red; $ok = $false }

    if (Get-Process -Name 'PSVR2Agent' -ErrorAction SilentlyContinue) { Write-Host '[OK]   Agent is running (icon in the notification area)' -ForegroundColor Green }
    else { Write-Host '[FAIL] Agent is not running - please sign out and sign in again' -ForegroundColor Yellow; $ok = $false }

    $headset = @(Get-CimInstance -ClassName Win32_PnPEntity |
        Where-Object { $_.ConfigManagerErrorCode -ne 45 -and $_.DeviceID -like 'USB\VID_054C&PID_0CDE*' })
    if ($headset.Count -gt 0) { Write-Host '[INFO] Headset (054C:0CDE) is currently ON' -ForegroundColor Green }
    else { Write-Host '[INFO] Headset (054C:0CDE) is currently OFF or not detected' -ForegroundColor Yellow }

    $todayLog = Join-Path $DataDir ('logs\watch-{0}.log' -f (Get-Date -Format 'yyyy-MM-dd'))
    if (Test-Path -LiteralPath $todayLog) {
        Write-Host '[OK]   Service log, last lines:' -ForegroundColor Green
        Get-Content -LiteralPath $todayLog -Tail 5 | ForEach-Object { Write-Host "       $_" }
    } else {
        Write-Host "[FAIL] No service log at $todayLog" -ForegroundColor Red; $ok = $false
    }

    Write-Host ''
    if ($ok) {
        Write-Host 'Done. Test: switch the headset off and on again - SteamVR should start after about 10 s.' -ForegroundColor Green
    } else {
        Write-Host 'Installation finished, but the self-test reported problems (see above).' -ForegroundColor Yellow
    }
} catch {
    Write-Host ''
    Write-Host ("ERROR: {0}" -f $_.Exception.Message) -ForegroundColor Red
    Write-Host ("at line {0}" -f $_.InvocationInfo.ScriptLineNumber)
}

Read-Host 'Press Enter to close' | Out-Null
