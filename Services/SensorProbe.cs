using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Sensors;

namespace HandheldDsuServer.Services;

/// <summary>
/// Developer tool (--probe): samples the raw WinRT accelerometer and gyrometer and prints
/// mean gravity vector, implied tilt angles and per-axis integrated rotation for guided moves.
/// Used to derive the fixed Legion Go 2 axis mapping from measured data.
/// </summary>
public static class SensorProbe
{
    private static readonly object Lock = new();
    private static float _ax, _ay, _az, _gx, _gy, _gz;
    private static long _lastGyroTicks;
    private static int _gyroEvents;
    private static uint _gyroIntervalMs;
    private static float _gyroMax;

    public static async Task<int> RunAsync(string[] args)
    {
        Accelerometer? acc = Accelerometer.GetDefault();
        Gyrometer? gyro = Gyrometer.GetDefault();
        if (acc is null || gyro is null)
        {
            Console.WriteLine("[PROBE] Accelerometer or gyrometer not available.");
            return 1;
        }

        acc.ReportInterval = Math.Max(acc.MinimumReportInterval, 8u);
        gyro.ReportInterval = Math.Max(gyro.MinimumReportInterval, 8u);
        _gyroIntervalMs = gyro.ReportInterval;
        acc.ReadingChanged += (_, e) =>
        {
            lock (Lock)
            {
                _ax = (float)e.Reading.AccelerationX;
                _ay = (float)e.Reading.AccelerationY;
                _az = (float)e.Reading.AccelerationZ;
            }
        };
        gyro.ReadingChanged += (_, e) =>
        {
            lock (Lock)
            {
                _gx = (float)e.Reading.AngularVelocityX;
                _gy = (float)e.Reading.AngularVelocityY;
                _gz = (float)e.Reading.AngularVelocityZ;
                _lastGyroTicks = Stopwatch.GetTimestamp();
                _gyroEvents++;
                _gyroMax = Math.Max(_gyroMax, Math.Max(Math.Abs(_gx), Math.Max(Math.Abs(_gy), Math.Abs(_gz))));
            }
        };

        Console.WriteLine($"[PROBE] Display orientation: {acc.ReadingTransform}  (WinRT sensor reports in the sensor's native frame)");
        await Task.Delay(500);

        if (args.Length > 1 && string.Equals(args[1], "move", StringComparison.OrdinalIgnoreCase))
        {
            Console.Beep(600, 150);
            await Task.Delay(2000);
            Console.Beep(1200, 300);
            Sample(args.Length > 2 ? args[2] : "move", 5, printAngles: false);
            Console.Beep(600, 300);
            return 0;
        }

        bool guided = args.Length > 1 && string.Equals(args[1], "guided", StringComparison.OrdinalIgnoreCase);
        int seconds = 4;

        Console.WriteLine($"[PROBE] Hold the device STILL in its current pose for {seconds}s...");
        Sample("static", seconds, printAngles: true);

        if (!guided)
        {
            if (args.Length > 1 && string.Equals(args[1], "poses", StringComparison.OrdinalIgnoreCase))
                await RunPosesAsync();
            return 0;
        }

        string[] moves =
        [
            "1/6 PITCH: lean the TOP edge AWAY from you ~25 deg (screen faces more upward)",
            "2/6 PITCH BACK: return the TOP edge TOWARD you to the starting pose",
            "3/6 ROLL: lower the RIGHT side ~25 deg (clockwise as seen from the front)",
            "4/6 ROLL BACK: return to the starting pose",
            "5/6 YAW: turn the device ~30 deg to the LEFT around the vertical axis (counter-clockwise from above)",
            "6/6 YAW BACK: turn ~30 deg to the RIGHT back to the starting pose"
        ];

        Console.WriteLine();
        Console.WriteLine("[PROBE] Pick the device up and hold it at the same ~70 deg pose. Starting in 8s...");
        await Task.Delay(8000);

        foreach (string move in moves)
        {
            Console.Beep(600, 150);
            Console.WriteLine();
            Console.WriteLine($"[PROBE] NEXT in 2s: {move}");
            await Task.Delay(2000);
            Console.Beep(1200, 300);
            Console.WriteLine("[PROBE] GO (3s window) - move smoothly, then hold still.");
            Sample(move, 3, printAngles: false);
        }

        RankGyroMappings();
        return 0;
    }

    private static async Task RunPosesAsync()
    {
        string[] poses =
        [
            "current ~70 deg kickstand pose", "flat on a table, screen up", "held upright vertical (90 deg)",
            "tilted ~45 deg", "upright, RIGHT side down ~30 deg (roll)", "upright, TOP edge toward you ~30 deg (pitch)",
            "upright, turned LEFT ~30 deg (yaw)", "back to the ~70 deg pose"
        ];

        Console.WriteLine("[PROBE] Pose test. Hold each pose STILL at the high beep for 3s. Starting in 8s...");
        await Task.Delay(8000);
        foreach (string pose in poses)
        {
            Console.WriteLine();
            Console.Beep(600, 150);
            Console.WriteLine($"[PROBE] Move to: {pose} (3s)...");
            await Task.Delay(3000);
            Console.Beep(1200, 300);
            var (ax, ay, az) = Average(3);
            var m = HandheldDsuServer.Models.LegionGoMotionMapper.Transform(ax, ay, az, 0, 0, 0, 0);
            Console.WriteLine($"[PROBE] {pose}: raw G X={ax:F3} Y={ay:F3} Z={az:F3} -> DSU AccX={m.AccX:F3} AccY={m.AccY:F3} AccZ={m.AccZ:F3}  screen tilt from horizontal={HandheldDsuServer.Models.MotionMath.TiltDegrees(m):F1} deg");
        }
    }

    private static (float, float, float) Average(int seconds)
    {
        var sw = Stopwatch.StartNew();
        double x = 0, y = 0, z = 0;
        int n = 0;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            lock (Lock)
            {
                x += _ax; y += _ay; z += _az;
            }
            n++;
            Thread.Sleep(5);
        }

        return ((float)(x / n), (float)(y / n), (float)(z / n));
    }

    private static readonly System.Collections.Generic.List<(double[] G0, double[] G1, double[] Theta)> Windows = new();

    /// <summary>
    /// Rotating the device by angle vector theta changes the gravity vector in the body frame by -(theta x g).
    /// Tries all 48 signed axis permutations of the gyro and ranks how well each explains the accelerometer change,
    /// revealing whether the gyro frame matches the accelerometer frame (identity) or needs swapping/inverting.
    /// </summary>
    private static void RankGyroMappings()
    {
        var results = new System.Collections.Generic.List<(string Name, double Err)>();
        int[][] perms = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];
        string[] axis = ["X", "Y", "Z"];

        foreach (int[] p in perms)
        {
            for (int signMask = 0; signMask < 8; signMask++)
            {
                double err = 0;
                foreach ((double[] g0, double[] g1, double[] th) in Windows)
                {
                    double[] t = new double[3];
                    for (int i = 0; i < 3; i++)
                        t[i] = th[p[i]] * (((signMask >> i) & 1) == 1 ? -1 : 1);

                    double[] pred =
                    [
                        -(t[1] * g0[2] - t[2] * g0[1]),
                        -(t[2] * g0[0] - t[0] * g0[2]),
                        -(t[0] * g0[1] - t[1] * g0[0])
                    ];
                    for (int i = 0; i < 3; i++)
                        err += Math.Pow((g1[i] - g0[i]) - pred[i], 2);
                }

                string name = string.Join(" ", new[] { 0, 1, 2 }.Select(i =>
                    $"{axis[i]}<-{(((signMask >> i) & 1) == 1 ? "-" : "+")}{axis[p[i]]}"));
                results.Add((name, err));
            }
        }

        double identity = results.First(r => r.Name == "X<-+X Y<-+Y Z<-+Z").Err;
        Console.WriteLine();
        Console.WriteLine($"[PROBE] Gyro-frame consistency (lower error = better fit). Identity mapping error = {identity:F4}");
        foreach ((string name, double err) in results.OrderBy(r => r.Err).Take(5))
            Console.WriteLine($"[PROBE]   {name}   error={err:F4}");
    }

    private static void Sample(string label, int seconds, bool printAngles)
    {
        var sw = Stopwatch.StartNew();
        double sax = 0, say = 0, saz = 0, sgx = 0, sgy = 0, sgz = 0;
        double ix = 0, iy = 0, iz = 0;
        int n = 0;
        double last = 0;
        float firstAx = 0, firstAy = 0, firstAz = 0, lastAx = 0, lastAy = 0, lastAz = 0;

        while (sw.Elapsed.TotalSeconds < seconds)
        {
            float ax, ay, az, gx, gy, gz;
            lock (Lock)
            {
                (ax, ay, az, gx, gy, gz) = (_ax, _ay, _az, _gx, _gy, _gz);
                if ((Stopwatch.GetTimestamp() - _lastGyroTicks) * 1000.0 / Stopwatch.Frequency > 200.0)
                    (gx, gy, gz) = (0f, 0f, 0f);
            }

            double t = sw.Elapsed.TotalSeconds;
            double dt = t - last;
            last = t;
            if (n == 0)
                (firstAx, firstAy, firstAz) = (ax, ay, az);
            (lastAx, lastAy, lastAz) = (ax, ay, az);

            sax += ax; say += ay; saz += az;
            sgx += gx; sgy += gy; sgz += gz;
            ix += gx * dt; iy += gy * dt; iz += gz * dt;
            n++;
            Thread.Sleep(4);
        }

        Console.WriteLine($"[PROBE] {label}: samples={n} gyroEvents={_gyroEvents} maxAbsGyro={_gyroMax:F2} interval={_gyroIntervalMs}ms");
        Console.WriteLine($"[PROBE]   mean accel G   X={sax / n:F3} Y={say / n:F3} Z={saz / n:F3}  |g|={Math.Sqrt(Math.Pow(sax / n, 2) + Math.Pow(say / n, 2) + Math.Pow(saz / n, 2)):F3}");
        Console.WriteLine($"[PROBE]   mean gyro d/s  X={sgx / n:F3} Y={sgy / n:F3} Z={sgz / n:F3}");
        Console.WriteLine($"[PROBE]   integrated deg X={ix:F1} Y={iy:F1} Z={iz:F1}");
        Console.WriteLine($"[PROBE]   accel delta G  X={lastAx - firstAx:F3} Y={lastAy - firstAy:F3} Z={lastAz - firstAz:F3}");

        // Gravity before/after plus integrated rotation (rad) for the gyro-vs-accelerometer consistency check
        const double Deg2Rad = Math.PI / 180.0;
        Windows.Add((
            new[] { (double)firstAx, firstAy, firstAz },
            new[] { (double)lastAx, lastAy, lastAz },
            new[] { ix * Deg2Rad, iy * Deg2Rad, iz * Deg2Rad }));

        if (printAngles)
        {
            double mx = sax / n, my = say / n, mz = saz / n;
            Console.WriteLine($"[PROBE]   angle of gravity from Z axis (screen normal): {Math.Acos(Math.Clamp(Math.Abs(mz) / Math.Sqrt(mx * mx + my * my + mz * mz), 0, 1)) * 180 / Math.PI:F1} deg");
            Console.WriteLine($"[PROBE]   atan2(Y,Z)={Math.Atan2(my, mz) * 180 / Math.PI:F1} deg  atan2(X,Z)={Math.Atan2(mx, mz) * 180 / Math.PI:F1} deg  atan2(X,Y)={Math.Atan2(mx, my) * 180 / Math.PI:F1} deg");
        }
    }
}



