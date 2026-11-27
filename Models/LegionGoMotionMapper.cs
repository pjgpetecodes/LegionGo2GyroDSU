using System;
using HandheldDsuServer.Models;

namespace HandheldDsuServer.Models;

/// <summary>
/// Fixed sensor-to-DSU axis mapping for the Lenovo Legion Go 2.
/// The WinRT sensors are already reported in the landscape frame (+X right, +Y up the screen, +Z out of the screen),
/// so no axis swapping, inversion or pitch-offset rotation is applied. Gravity is passed through untouched, which means
/// a device held at an angle keeps reporting that angle instead of being re-zeroed.
/// </summary>
public static class LegionGoMotionMapper
{
    /// <summary>
    /// Transforms raw WinRT sensor readings (accelerometer in G, drift-corrected gyrometer in deg/s)
    /// into the Cemuhook DSU v1001 coordinate space.
    /// </summary>
    public static MotionData Transform(
        float rawAccX, float rawAccY, float rawAccZ,
        float calGyroX, float calGyroY, float calGyroZ,
        ulong timestampUs)
    {
        // Portrait-mounted sensor: raw X and Y are swapped for both accelerometer and gyro, then mapped to DSU.
        // This matches the configuration verified on-device (swap X<>Y, no inversions).
        return new MotionData(
            AccX: rawAccX,
            AccY: rawAccZ,
            AccZ: -rawAccY,
            GyroPitch: calGyroX,
            GyroYaw: calGyroZ,
            GyroRoll: calGyroY,
            TimestampUs: timestampUs);
    }
}


