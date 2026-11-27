# LegionGo2GyroDSU

> **Credit:** This project is a fork of [brktlhylmz/HandheldGyroDSU](https://github.com/brktlhylmz/HandheldGyroDSU) by Burak Talha Yilmaz, which provides the original DSU server, sensor engine and companion app. This fork strips it back to a minimal Legion Go 2 only server. Many thanks to the original author. Licensed under GPL-3.0, as is the original.

## Legion Go 2 DSU Server

A minimal Cemuhook DSU (v1001) motion server for the **Lenovo Legion Go 2**. It reads the built-in gyroscope and accelerometer through the Windows sensor API and streams them over UDP (default port `26760`) to emulators such as Cemu, Yuzu/Sudachi/Citron, Ryujinx, Dolphin, Vita3K and PCSX2. No drivers are required.

The window shows live accelerometer/gyro readouts, the screen tilt angle and a **Calibrate** button. It can live in the system tray and start with Windows.

## Fixed axis mapping (no profiles)

The Legion Go 2 reports its sensors in the landscape frame, so the app applies one fixed mapping and has no invert/swap toggles. Gravity is never re-zeroed: holding the device at any angle (e.g. ~70° on a kickstand) keeps reporting that angle. **Calibrate** only measures gyro drift (hold the device still for one second).

## Build and run

```powershell
dotnet build .\LegionGo2GyroDSU.sln -c Release
.\HandheldDsuWidget\bin\Release\net10.0-windows10.0.19041.0\LegionGo2GyroDSU.exe
```

Headless console server: `HandheldDsuServer.exe` (press `C` to calibrate, `Q` to quit). Protocol self-test: `HandheldDsuServer.exe --self-test`.

## Sensor probe (developer tool)

```powershell
HandheldDsuServer.exe --probe            # static reading: gravity vector and tilt angle
HandheldDsuServer.exe --probe poses      # beep-guided poses, prints raw and mapped DSU values per pose
HandheldDsuServer.exe --probe guided     # beep-guided moves; ranks every gyro axis/sign mapping against the accelerometer
```

Use it to verify or retune `Models/LegionGoMotionMapper.cs`.

## Emulator setup

Add a DSU motion source in your emulator pointing at `127.0.0.1`, port `26760` (Cemu: Input settings > Motion source > DSU). Start LegionGo2GyroDSU first, then calibrate once with the device still.

## License and credits

GPL-3.0, see [LICENSE](LICENSE). Forked from [brktlhylmz/HandheldGyroDSU](https://github.com/brktlhylmz/HandheldGyroDSU); original copyright remains with its author.
