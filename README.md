# Legion Go 2 DSU Server

A minimal Cemuhook DSU (v1001) motion server for the **Lenovo Legion Go 2**. It reads the built-in gyroscope and accelerometer through the Windows sensor API and streams them over UDP (default port `26760`) to emulators such as Cemu, Yuzu/Sudachi/Citron, Ryujinx, Dolphin, Vita3K and PCSX2. No drivers are required.

The window shows live accelerometer/gyro readouts, the screen tilt angle and a **Calibrate** button. It can live in the system tray and start with Windows.

## Fixed axis mapping (no profiles)

The Legion Go 2 reports its sensors in the landscape frame, so the app applies one fixed mapping and has no invert/swap toggles. Gravity is never re-zeroed: holding the device at any angle (e.g. ~70° on a kickstand) keeps reporting that angle. **Calibrate** only measures gyro drift (hold the device still for one second).

## Build and run

```powershell
dotnet build .\HandheldGyroDSU.sln -c Release
.\HandheldDsuWidget\bin\Release\net10.0-windows10.0.19041.0\HandheldGyroDSU.exe
```

Headless console server: `HandheldDsuServer.exe` (press `C` to calibrate, `Q` to quit). Protocol self-test: `HandheldDsuServer.exe --self-test`.

## Sensor probe (developer tool)

```powershell
HandheldDsuServer.exe --probe            # static reading: gravity vector and tilt angle
HandheldDsuServer.exe --probe poses      # beep-guided poses, prints raw and mapped DSU values per pose
HandheldDsuServer.exe --probe guided     # beep-guided moves; ranks every gyro axis/sign mapping against the accelerometer
```

Use it to verify or retune `Models/LegionGoMotionMapper.cs`.

## License

See [LICENSE](LICENSE).
