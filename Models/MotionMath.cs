using System;

namespace HandheldDsuServer.Models;

public static class MotionMath
{
    /// <summary>
    /// Angle of the screen plane from horizontal in degrees, derived from the DSU gravity vector
    /// (0 = lying flat, 90 = held upright).
    /// </summary>
    public static float TiltDegrees(MotionData m)
    {
        float horizontalMag = MathF.Sqrt((m.AccX * m.AccX) + (m.AccZ * m.AccZ));
        return MathF.Atan2(horizontalMag, MathF.Abs(m.AccY)) * 180f / MathF.PI;
    }
}
