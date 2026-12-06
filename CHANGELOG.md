# Changelog

All notable changes to this project are documented in this file.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [0.2.0] - 2026-12-06

### Changed
- All code comments, log messages, tray menu entries, setup output and docs are now in English.
  Log lines written by earlier builds stay in German (e.g. `HEADSET AN` is now `HEADSET ON`).
- `ANLEITUNG.md` replaced by `README.md`.

## [0.1.0] - 2026-12-06

### Added
- Windows service `PSVR2Watch`: detects the PS VR2 headset (`USB\VID_054C&PID_0CDE`) via
  `Win32_DeviceChangeEvent`, with a check at startup, a safety check every 60 s and a polling fallback.
- Tray agent `PSVR2Agent`: starts SteamVR when the headset is switched on and closes it
  30 s after it is switched off (WM_CLOSE to the "SteamVR Status" window, hard kill after 20 s).
- Usage log with days since last use and SteamVR / PS VR2 App build IDs.
- `Setup.cmd` / `Setup.ps1`: install, repair and uninstall; compiles with the C# compiler built into Windows.
