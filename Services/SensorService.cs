using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using HandheldDsuServer.Models;
using Windows.Devices.Sensors;

namespace HandheldDsuServer.Services;

/// <summary>
/// Manages the internal WinRT IMU sensors (Gyrometer + Accelerometer) of the Legion Go 2,
/// providing event-driven sampling, sleep/resume recovery and gyro drift-bias calibration.
/// </summary>
public sealed class SensorService : IDisposable
{
    private const double GyroStaleMs = 200.0;

    private readonly object _lock = new();

    private Gyrometer? _gyrometer;
    private Accelerometer? _accelerometer;
    private Thread? _sensorThread;
    private volatile bool _stopRequested;
    private readonly ManualResetEventSlim _initCompleted = new(false);

    private float _rawAccX;
    private float _rawAccY;
    private float _rawAccZ = -1.0f;

    private float _rawGyroX;
    private float _rawGyroY;
    private float _rawGyroZ;

    private long _lastGyroEventTimestamp;
    private long _lastAccelEventTimestamp;
    private long _gyroEventsReceived;
    private long _accelEventsReceived;
    private volatile bool _rebindRequested;
    private int _sensorRecoveryCount;

    private GyroBias _gyroBias = GyroBias.Zero;
    private volatile bool _isCalibrating;
    private volatile int _calibrationProgressPercent = 100;

    public bool IsGyroAvailable { get; private set; }
    public bool IsAccelerometerAvailable { get; private set; }
    public uint GyroReportIntervalMs { get; private set; } = 10;
    public uint AccelReportIntervalMs { get; private set; } = 10;
    public long GyroEventsReceived => Interlocked.Read(ref _gyroEventsReceived);
    public long AccelEventsReceived => Interlocked.Read(ref _accelEventsReceived);
    public int SensorRecoveryCount => Volatile.Read(ref _sensorRecoveryCount);
    public bool IsCalibrating => _isCalibrating;
    public int CalibrationProgressPercent => _calibrationProgressPercent;
    public GyroBias CurrentBias => _gyroBias;

    public SensorService(AppSettings? settings = null)
    {
        if (settings is not null && (settings.BiasX != 0f || settings.BiasY != 0f || settings.BiasZ != 0f))
        {
            _gyroBias = new GyroBias(settings.BiasX, settings.BiasY, settings.BiasZ);
        }
    }

    public void RequestSensorRebind() => _rebindRequested = true;

    /// <summary>Returns the latest raw sensor values (accelerometer in G, gyrometer in deg/s) for diagnostics.</summary>
    public (float AccX, float AccY, float AccZ, float GyroX, float GyroY, float GyroZ) GetRawSnapshot()
    {
        lock (_lock)
        {
            return (_rawAccX, _rawAccY, _rawAccZ, _rawGyroX, _rawGyroY, _rawGyroZ);
        }
    }

    public void Initialize()
    {
        if (_sensorThread is not null)
            return;

        _stopRequested = false;
        _sensorThread = new Thread(SensorWorkerLoop)
        {
            Name = "WinRT-IMU-EventThread",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _sensorThread.SetApartmentState(ApartmentState.MTA);
        _sensorThread.Start();

        _initCompleted.Wait(TimeSpan.FromMilliseconds(2500));
    }

    private void SensorWorkerLoop()
    {
        try
        {
            BindSensors();
            _initCompleted.Set();

            long lastLoopTicks = Stopwatch.GetTimestamp();
            long lastWatchdogCheckTicks = lastLoopTicks;

            while (!_stopRequested)
            {
                Thread.Sleep(100);
                if (_stopRequested)
                    break;

                long nowTicks = Stopwatch.GetTimestamp();
                double loopDeltaMs = (nowTicks - lastLoopTicks) * 1000.0 / Stopwatch.Frequency;
                lastLoopTicks = nowTicks;

                // A 100ms sleep that took > 2.5 seconds means the system just woke from sleep/hibernate.
                if (loopDeltaMs > 2500.0 || _rebindRequested)
                {
                    _rebindRequested = false;
                    Thread.Sleep(600);
                    RebindSensorsInternal();
                    lastLoopTicks = Stopwatch.GetTimestamp();
                    lastWatchdogCheckTicks = lastLoopTicks;
                    continue;
                }

                double sinceWatchdogMs = (nowTicks - lastWatchdogCheckTicks) * 1000.0 / Stopwatch.Frequency;
                if (sinceWatchdogMs >= 4000.0)
                {
                    lastWatchdogCheckTicks = nowTicks;
                    CheckSensorHealthAndPollFallback(nowTicks);
                }
            }
        }
        finally
        {
            _initCompleted.Set();
            UnbindSensors();
        }
    }

    private void BindSensors()
    {
        long now = Stopwatch.GetTimestamp();
        try
        {
            _gyrometer = Gyrometer.GetDefault();
            if (_gyrometer is not null)
            {
                uint minGyro = _gyrometer.MinimumReportInterval;
                GyroReportIntervalMs = Math.Clamp(minGyro, 4u, 16u);
                _gyrometer.ReportInterval = GyroReportIntervalMs;
                _gyrometer.ReadingChanged += OnGyrometerReadingChanged;
                Interlocked.Exchange(ref _lastGyroEventTimestamp, now);
                IsGyroAvailable = true;
            }
        }
        catch
        {
            _gyrometer = null;
        }

        try
        {
            _accelerometer = Accelerometer.GetDefault();
            if (_accelerometer is not null)
            {
                uint minAccel = _accelerometer.MinimumReportInterval;
                AccelReportIntervalMs = Math.Clamp(minAccel, 4u, 16u);
                _accelerometer.ReportInterval = AccelReportIntervalMs;
                _accelerometer.ReadingChanged += OnAccelerometerReadingChanged;
                Interlocked.Exchange(ref _lastAccelEventTimestamp, now);
                IsAccelerometerAvailable = true;
            }
        }
        catch
        {
            _accelerometer = null;
        }
    }

    private void UnbindSensors()
    {
        try
        {
            if (_gyrometer is not null)
            {
                _gyrometer.ReadingChanged -= OnGyrometerReadingChanged;
                _gyrometer.ReportInterval = 0;
            }
        }
        catch
        {
            // Ignore cleanup exceptions on stale COM handle
        }
        finally
        {
            _gyrometer = null;
        }

        try
        {
            if (_accelerometer is not null)
            {
                _accelerometer.ReadingChanged -= OnAccelerometerReadingChanged;
                _accelerometer.ReportInterval = 0;
            }
        }
        catch
        {
            // Ignore cleanup exceptions on stale COM handle
        }
        finally
        {
            _accelerometer = null;
        }
    }

    private void RebindSensorsInternal()
    {
        UnbindSensors();
        BindSensors();
        Interlocked.Increment(ref _sensorRecoveryCount);
    }

    private void CheckSensorHealthAndPollFallback(long nowTicks)
    {
        if (!IsGyroAvailable && !IsAccelerometerAvailable)
            return;

        long lastGyro = Interlocked.Read(ref _lastGyroEventTimestamp);
        long lastAccel = Interlocked.Read(ref _lastAccelEventTimestamp);
        double gyroSilenceMs = lastGyro > 0 ? (nowTicks - lastGyro) * 1000.0 / Stopwatch.Frequency : 9999.0;
        double accelSilenceMs = lastAccel > 0 ? (nowTicks - lastAccel) * 1000.0 / Stopwatch.Frequency : 9999.0;

        if (gyroSilenceMs < 3500.0 && accelSilenceMs < 3500.0)
            return;

        try
        {
            if (_gyrometer is not null)
            {
                GyrometerReading? g = _gyrometer.GetCurrentReading();
                if (g is not null)
                {
                    float gx = (float)g.AngularVelocityX;
                    float gy = (float)g.AngularVelocityY;
                    float gz = (float)g.AngularVelocityZ;

                    // Hardware is moving (> 2.5 deg/s) while ReadingChanged stayed silent for > 3.5s:
                    // the WinRT event subscription was dropped after Modern Standby, so rebind it.
                    if (MathF.Abs(gx - _rawGyroX) > 2.5f ||
                        MathF.Abs(gy - _rawGyroY) > 2.5f ||
                        MathF.Abs(gz - _rawGyroZ) > 2.5f)
                    {
                        RebindSensorsInternal();
                        return;
                    }
                }
            }

            if (_accelerometer is not null)
            {
                AccelerometerReading? a = _accelerometer.GetCurrentReading();
                if (a is not null)
                {
                    lock (_lock)
                    {
                        _rawAccX = (float)a.AccelerationX;
                        _rawAccY = (float)a.AccelerationY;
                        _rawAccZ = (float)a.AccelerationZ;
                    }
                }
            }
        }
        catch
        {
            // COM / WinRT sensor handle invalidated after sleep or driver reset
            RebindSensorsInternal();
        }
    }

    private void OnGyrometerReadingChanged(Gyrometer sender, GyrometerReadingChangedEventArgs args)
    {
        GyrometerReading reading = args.Reading;
        lock (_lock)
        {
            _rawGyroX = (float)reading.AngularVelocityX;
            _rawGyroY = (float)reading.AngularVelocityY;
            _rawGyroZ = (float)reading.AngularVelocityZ;
        }
        Interlocked.Exchange(ref _lastGyroEventTimestamp, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _gyroEventsReceived);
    }

    private void OnAccelerometerReadingChanged(Accelerometer sender, AccelerometerReadingChangedEventArgs args)
    {
        AccelerometerReading reading = args.Reading;
        lock (_lock)
        {
            _rawAccX = (float)reading.AccelerationX;
            _rawAccY = (float)reading.AccelerationY;
            _rawAccZ = (float)reading.AccelerationZ;
        }
        Interlocked.Exchange(ref _lastAccelEventTimestamp, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _accelEventsReceived);
    }

    /// <summary>
    /// Averages the gyro for one second while the device is held still and stores it as the drift bias.
    /// Only the gyro is calibrated: gravity (device tilt) is never re-zeroed.
    /// </summary>
    public async Task CalibrateAsync(CancellationToken cancellationToken = default)
    {
        if (_isCalibrating)
            return;

        _isCalibrating = true;
        _calibrationProgressPercent = 0;

        try
        {
            const int durationMs = 1000;
            const int sampleIntervalMs = 20;
            int totalSteps = durationMs / sampleIntervalMs;

            double sumX = 0, sumY = 0, sumZ = 0;
            int stationaryCount = 0;

            for (int step = 0; step < totalSteps; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                (_, _, _, float gx, float gy, float gz) = GetFreshGyro();
                if (MathF.Abs(gx) <= 1.8f && MathF.Abs(gy) <= 1.8f && MathF.Abs(gz) <= 1.8f)
                {
                    sumX += gx;
                    sumY += gy;
                    sumZ += gz;
                    stationaryCount++;
                }

                _calibrationProgressPercent = (int)((step + 1) * 100.0 / totalSteps);
                await Task.Delay(sampleIntervalMs, cancellationToken);
            }

            if (stationaryCount > 0)
            {
                _gyroBias = new GyroBias(
                    BiasX: Math.Clamp((float)(sumX / stationaryCount), -1.5f, 1.5f),
                    BiasY: Math.Clamp((float)(sumY / stationaryCount), -1.5f, 1.5f),
                    BiasZ: Math.Clamp((float)(sumZ / stationaryCount), -1.5f, 1.5f));
            }
        }
        finally
        {
            _calibrationProgressPercent = 100;
            _isCalibrating = false;
        }
    }

    // The IMU driver stops raising ReadingChanged while the device is perfectly still, so a stale value counts as zero rotation.
    private (float, float, float, float GyroX, float GyroY, float GyroZ) GetFreshGyro()
    {
        long lastTicks = Interlocked.Read(ref _lastGyroEventTimestamp);
        double elapsedMs = (Stopwatch.GetTimestamp() - lastTicks) * 1000.0 / Stopwatch.Frequency;
        lock (_lock)
        {
            return elapsedMs > GyroStaleMs
                ? (_rawAccX, _rawAccY, _rawAccZ, 0f, 0f, 0f)
                : (_rawAccX, _rawAccY, _rawAccZ, _rawGyroX, _rawGyroY, _rawGyroZ);
        }
    }

    public MotionData GetProcessedMotionData()
    {
        long nowTicks = Stopwatch.GetTimestamp();
        ulong timestampUs = (ulong)(nowTicks * 1_000_000.0 / Stopwatch.Frequency);
        GyroBias bias = _gyroBias;

        (float ax, float ay, float az, float gx, float gy, float gz) = GetFreshGyro();

        // A stale (zeroed) gyro is not offset by the drift bias; real readings are.
        bool gyroActive = gx != 0f || gy != 0f || gz != 0f;
        if (gyroActive)
        {
            gx -= bias.BiasX;
            gy -= bias.BiasY;
            gz -= bias.BiasZ;
        }

        return LegionGoMotionMapper.Transform(ax, ay, az, gx, gy, gz, timestampUs);
    }

    public void Dispose()
    {
        _stopRequested = true;
        _initCompleted.Dispose();
    }
}
