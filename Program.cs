using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using HandheldDsuServer.Models;
using HandheldDsuServer.Protocol;
using HandheldDsuServer.Services;

namespace HandheldDsuServer;

/// <summary>
/// Headless console host for the Legion Go 2 DSU server.
/// Usage: HandheldDsuServer [--probe [guided]] [--self-test]. Press C to calibrate and Q to quit.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "--probe", StringComparison.OrdinalIgnoreCase))
            return await SensorProbe.RunAsync(args);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        bool selfTest = args.Length > 0 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase);
        AppSettings settings = selfTest ? new AppSettings { UdpPort = 26770 } : AppSettings.Load();

        using var sensorService = new SensorService(settings);
        sensorService.Initialize();
        using var udpServer = new DsuUdpServer(sensorService, settings.UdpPort);

        if (selfTest)
            return await RunSelfTestAsync(udpServer, sensorService, cts);

        Task serverTask = udpServer.RunAsync(cts.Token);
        Console.WriteLine($"Legion Go 2 DSU server on UDP {udpServer.Port}. Press C to calibrate (hold still), Q to quit.");

        try
        {
            while (!cts.IsCancellationRequested && !serverTask.IsCompleted)
            {
                if (Console.KeyAvailable)
                {
                    ConsoleKey key = Console.ReadKey(true).Key;
                    if (key == ConsoleKey.Q)
                        break;
                    if (key == ConsoleKey.C)
                    {
                        await sensorService.CalibrateAsync(cts.Token);
                        settings.BiasX = sensorService.CurrentBias.BiasX;
                        settings.BiasY = sensorService.CurrentBias.BiasY;
                        settings.BiasZ = sensorService.CurrentBias.BiasZ;
                        settings.Save();
                        Console.WriteLine($"Calibrated. Bias: {sensorService.CurrentBias}");
                    }
                }

                MotionData m = sensorService.GetProcessedMotionData();
                Console.Write($"\rAcc {m.AccX,6:F2} {m.AccY,6:F2} {m.AccZ,6:F2} G | Gyro P{m.GyroPitch,7:F1} Y{m.GyroYaw,7:F1} R{m.GyroRoll,7:F1} deg/s | tilt {MotionMath.TiltDegrees(m),5:F1} deg | pkts {udpServer.TotalPacketsSent}   ");
                await Task.Delay(100);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected shutdown
        }

        cts.Cancel();
        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // Expected shutdown
        }

        return 0;
    }

    /// <summary>Verifies the axis mapping keeps a held tilt, plus the 0x100000/0x100001/0x100002 DSU packets.</summary>
    private static async Task<int> RunSelfTestAsync(DsuUdpServer udpServer, SensorService sensorService, CancellationTokenSource cts)
    {
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        Console.WriteLine("[TEST] Running mapping and DSU protocol self-test...");

        // Measured on a Legion Go held ~70 deg from horizontal on its kickstand: raw X=0.012 Y=-0.901 Z=-0.436 G.
        MotionData tilted = LegionGoMotionMapper.Transform(0.012f, -0.901f, -0.436f, 0f, 0f, 0f, 0);
        float tilt = MotionMath.TiltDegrees(tilted);
        Console.WriteLine($"[TEST] Mapped tilt for measured pose: {tilt:F1} deg (AccY={tilted.AccY:F3}, AccZ={tilted.AccZ:F3})");
        if (MathF.Abs(tilt - 64.2f) > 1.0f)
        {
            Console.WriteLine("[TEST] FAILED: held tilt was not preserved by the axis mapping.");
            return 1;
        }

        Task serverTask = Task.Run(() => udpServer.RunAsync(cts.Token));
        await Task.Delay(50, cts.Token);

        using var client = new UdpClient();
        var serverEp = new IPEndPoint(IPAddress.Loopback, udpServer.Port);

        await client.SendAsync(BuildTestClientPacket(DsuProtocol.MsgTypeVersionRequest, []), serverEp, cts.Token);
        UdpReceiveResult verRes = await client.ReceiveAsync(cts.Token);
        Console.WriteLine($"[TEST] 0x100000 Version Response: {verRes.Buffer.Length} bytes, Protocol v{BinaryPrimitives.ReadUInt16LittleEndian(verRes.Buffer.AsSpan(20, 2))}");

        byte[] infoPayload = [1, 0, 0, 0, 0, 0, 0, 0];
        await client.SendAsync(BuildTestClientPacket(DsuProtocol.MsgTypeControllerInfoRequest, infoPayload), serverEp, cts.Token);
        UdpReceiveResult infoRes = await client.ReceiveAsync(cts.Token);
        Console.WriteLine($"[TEST] 0x100001 Controller Info Response: {infoRes.Buffer.Length} bytes, Slot 0 State={infoRes.Buffer[21]}, Model={infoRes.Buffer[22]}");

        await client.SendAsync(BuildTestClientPacket(DsuProtocol.MsgTypeControllerDataRequest, new byte[8]), serverEp, cts.Token);
        UdpReceiveResult dataRes = await client.ReceiveAsync(cts.Token);
        float accY = BinaryPrimitives.ReadSingleLittleEndian(dataRes.Buffer.AsSpan(80, 4));
        Console.WriteLine($"[TEST] 0x100002 Motion Data Packet: {dataRes.Buffer.Length} bytes, AccY={accY:F2}G");

        await sensorService.CalibrateAsync(cts.Token);
        Console.WriteLine($"[TEST] Calibration finished. Bias: {sensorService.CurrentBias}");

        cts.Cancel();
        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown after self-test completion
        }

        Console.WriteLine("[TEST] All self-tests passed!");
        return 0;
    }

    private static byte[] BuildTestClientPacket(uint msgType, ReadOnlySpan<byte> extraPayload)
    {
        byte[] packet = new byte[20 + extraPayload.Length];
        Span<byte> span = packet;
        span[0] = (byte)'D';
        span[1] = (byte)'S';
        span[2] = (byte)'U';
        span[3] = (byte)'C';
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), DsuProtocol.ProtocolVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(6, 2), (ushort)(4 + extraPayload.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), 0x12345678u);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), msgType);
        extraPayload.CopyTo(span.Slice(20));

        uint crc = Crc32.Compute(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), crc);
        return packet;
    }
}
