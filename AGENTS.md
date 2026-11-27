# AGENTS.md

This repository is a deliberately small **Legion Go 2 DSU server**. Keep it that way.

- **English only**: code, comments, UI text, log messages and Conventional Commit messages (`feat(...)`, `fix(...)`). UI strings are plain English; there is no localization layer.
- **Scope**: `HandheldDsuServer` (root project: WinRT sensors, 250 Hz Cemuhook DSU UDP server, `--probe`/`--self-test` console host) and `HandheldDsuWidget` (WPF window with readouts + Calibrate, tray, start with Windows). No profiles, automation, gyro-mouse, emulator patchers, updater or IPC.
- **Axis mapping**: a single fixed mapping in `Models/LegionGoMotionMapper.cs`. Never re-introduce pitch-offset/rest-pose rotation or invert/swap toggles; they zero the reported tilt when the device is held at an angle. Change the mapping only from measured data (`--probe poses` / `--probe guided`).
- **Driverless**: no kernel drivers (ViGEmBus, HidHide).
- **Verification**: stop any running `LegionGo2GyroDSU` process, then `dotnet build .\LegionGo2GyroDSU.sln -c Release` must show `0 Warning(s)` and `0 Error(s)`, and `HandheldDsuServer.exe --self-test` must pass.
