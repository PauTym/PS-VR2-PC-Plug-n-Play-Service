# PS VR2 Watch

Plug-and-play helper for using the PlayStation VR2 headset on a Windows PC with the official PC adapter.
Switch the headset on and SteamVR starts by itself. Switch it off and SteamVR closes 30 seconds later.

> **Not affiliated with Sony Interactive Entertainment or Valve.** "PlayStation", "PS VR2" and "SteamVR"
> are trademarks of their respective owners. This is an unofficial community tool.

## How it works

PS VR2 Watch has two parts:

- **Service `PSVR2Watch`** (runs in the background, even when nobody is signed in). It checks once at startup
  whether the headset is on, and after that Windows reports every device change to it directly (the same
  source Device Manager uses, no constant polling). It writes a log with the days since last use and the
  versions of SteamVR and the PS VR2 App, which helps to find out why the room setup sometimes gets lost.
- **Agent `PSVR2Agent`** (small icon in the notification area). It starts SteamVR when the service reports
  "headset on" and closes SteamVR 30 seconds after the headset is switched off. It closes SteamVR the same way
  as clicking the X on the "SteamVR Status" window, and only kills the processes if that hangs for 20 seconds.

The headset is detected by its fixed USB ID `USB\VID_054C&PID_0CDE`. The service sends `ON` / `OFF` to the agent
over the named pipe `PSVR2Watch`.

Nothing is downloaded. Setup compiles the sources in `src` with the C# compiler that ships with Windows
(.NET Framework 4.x), so no SDK or Visual Studio is needed.

## Requirements

- Windows 10 or 11 (64-bit) with .NET Framework 4.x (included in Windows)
- PS VR2 headset with the official PC adapter
- Steam with SteamVR and the PlayStation VR2 App installed

## Install

1. Download this repository (**Code → Download ZIP**) and extract it, e.g. to `Downloads\psvr2-watch`.
2. Close Steam and SteamVR.
3. **Double-click `Setup.cmd`.** Windows asks once for admin rights (UAC), then the setup window opens.
4. At the end a **self-test** runs and prints three `[OK]` lines and one `[INFO]` line saying whether the headset
   is currently on. If you see `[FAIL]`, please open an issue and include the output.

## Test

1. Switch the headset off and wait about 40 seconds.
2. Switch the headset on. SteamVR should start after about 10 seconds.
3. Switch the headset off. SteamVR should close after about 35 seconds.
4. Right-click the tray icon → **Open log folder**. `watch-<date>.log` contains lines like
   `HEADSET ON | 3.2 days since last use | SteamVR ... | PS VR2 App ...`.

## Logs

| Log | Location |
| --- | --- |
| Service | `C:\ProgramData\PSVR2Watch\logs\watch-<date>.log` |
| Agent | `%LOCALAPPDATA%\PSVR2Watch\logs\agent-<date>.log` |

Log lines worth searching for:

| Line | Meaning |
| --- | --- |
| `Service started. Patterns: ...` | Service is up, shows the configured `match=` IDs |
| `Subscribed to device events (check on every change + every 60 s)` | Event-based detection works |
| `Device events not available (...), polling every 3 s` | Fallback: Windows delivered no device events |
| `HEADSET ON \| ... days since last use \| SteamVR ... \| PS VR2 App ...` | Headset switched on. `(UPDATED since last use, previously ...)` marks a version change |
| `HEADSET OFF \| session ... min` | Headset switched off |
| `Closing SteamVR gracefully (WM_CLOSE sent to N SteamVR window(s))` | Agent is closing SteamVR |
| `SteamVR closed gracefully` / `SteamVR hangs while closing - killing processes` | Result of closing |

Log files written before version 0.2 are in German (for example `HEADSET AN`, `Geraete-Ereignisse abonniert`).

## Settings

`C:\ProgramData\PSVR2Watch\config.ini` (open it in a text editor as admin):

| Setting | Default | Meaning |
| --- | --- | --- |
| `match=` | `USB\VID_054C&PID_0CDE` | Fixed USB ID of the headset |
| `startDelaySeconds` | 8 | Delay after switching the headset on before SteamVR is started |
| `startVerifySeconds` | 60 | Check after this many seconds whether SteamVR is running (one retry) |
| `stopSteamVrOnOff` | true | Close SteamVR when the headset is switched off |
| `stopDelaySeconds` | 30 | Delay before SteamVR is closed |
| `startPsvr2App` | false | Also start the PS VR2 App |
| `pollSeconds`, `onDebounceSeconds`, `offDebounceSeconds` | 3, 3, 5 | Polling fallback and debounce times |

After changing settings, restart the service (`services.msc` → PS VR2 Watch → Restart) or run Setup and choose **Repair**.

## Troubleshooting

- Console test run (stop the service in `services.msc` first):
  `& "C:\Program Files\PSVR2Watch\PSVR2Watch.exe" --console`
- List all Sony devices currently present:
  `& "C:\Program Files\PSVR2Watch\PSVR2Watch.exe" --list`
- Tray menu: **Start SteamVR now**, **Close SteamVR**, **Reload configuration**, **Open log folder**, **Exit agent**.

## Repair or uninstall

Like normal software: **double-click `Setup.cmd` again** (the same file you installed with). Windows asks once
for admin rights, then Setup detects the existing installation and shows a menu:

| Choice | What happens |
| --- | --- |
| 1 Repair | Recompile, set up service and autostart again. Settings are kept. |
| 2 Uninstall | Remove service, autostart entry and program folder. Setup asks whether settings and logs should be deleted too. |
| 3 Cancel | Change nothing. |

**Uninstall step by step**

1. Double-click `Setup.cmd` and confirm the Windows admin prompt.
2. Type `2` (Uninstall) and press Enter.
3. Answer `y` to also delete settings and logs, or press Enter to keep them (useful for a later reinstall
   or for a bug report).
4. Press Enter to close the window. The service, the tray icon and the autostart entry are gone.

**Repair** (type `1`) is the first thing to try if something stops working, for example after a Windows update
or after you changed `config.ini`. It rebuilds the programs, sets up the service and autostart again and keeps
your settings.

If you deleted the downloaded folder in the meantime, download the repository again and run `Setup.cmd` from there.

Uninstall without any questions (for scripts), from the repository folder in PowerShell:
`powershell -NoProfile -ExecutionPolicy Bypass -File .\Setup.ps1 -Action Uninstall -RemoveData`

### What Setup changes on your system

- `C:\Program Files\PSVR2Watch` (compiled programs)
- `C:\ProgramData\PSVR2Watch` (configuration, state, logs)
- Windows service `PSVR2Watch` (automatic start, restart on failure)
- Registry value `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\PSVR2Agent`

## Repository layout

```
Setup.cmd          double-click entry point (starts Setup.ps1 elevated)
Setup.ps1          install / repair / uninstall
src/Common.cs      shared code: paths, config.ini parser, logger
src/WatchService.cs  Windows service: device detection, named pipe server, usage log
src/Agent.cs       tray agent: starts and closes SteamVR
```

## Contributing

The sources must stay **C# 5** (no `$"..."` strings, no `?.`) because they are compiled by the .NET Framework 4.x
`csc.exe` built into Windows. Keep `Setup.ps1` ASCII-only, since Windows PowerShell 5.1 reads files without a BOM
as ANSI.

## License

[MIT](LICENSE)
