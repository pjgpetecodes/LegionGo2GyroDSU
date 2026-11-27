using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using HandheldDsuServer.Models;
using HandheldDsuServer.Services;
using HandheldDsuWidget.Services;

namespace HandheldDsuWidget;

/// <summary>
/// Minimal UI: live sensor readouts and a Calibrate button. Hosts the DSU server in-process.
/// </summary>
public partial class MainWindow : Window
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly SensorService _sensorService;
    private readonly DsuUdpServer _udpServer;
    private readonly CancellationTokenSource _cts = new();
    private readonly SystemTrayService _trayService = new();
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _exitRequested;

    public MainWindow()
    {
        InitializeComponent();

        _sensorService = new SensorService(_settings);
        _sensorService.Initialize();
        _udpServer = new DsuUdpServer(_sensorService, _settings.UdpPort);
        _ = _udpServer.RunAsync(_cts.Token);

        StartWithWindowsCheck.IsChecked = StartupManager.IsStartupEnabled();

        _uiTimer.Tick += (_, _) => RefreshReadouts();
        _uiTimer.Start();

        SourceInitialized += (_, _) =>
        {
            _trayService.Initialize(this, "Legion Go 2 DSU (click: show/hide)");
            _trayService.TrayLeftClicked += (_, _) => Dispatcher.Invoke(ToggleWindowVisibility);
            _trayService.TrayRightClicked += (_, _) => Dispatcher.Invoke(ShowContextMenu);
            _trayService.PowerResumed += (_, _) => _sensorService.RequestSensorRebind();
        };
    }

    public void HideToTray() => Hide();

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void ToggleWindowVisibility()
    {
        if (IsVisible && WindowState != WindowState.Minimized)
            HideToTray();
        else
            ShowFromTray();
    }

    private void ShowContextMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var showItem = new System.Windows.Controls.MenuItem { Header = IsVisible ? "Hide window" : "Show window" };
        showItem.Click += (_, _) => ToggleWindowVisibility();
        var calibrateItem = new System.Windows.Controls.MenuItem { Header = "Calibrate" };
        calibrateItem.Click += async (_, _) => await CalibrateAsync();
        var exitItem = new System.Windows.Controls.MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) =>
        {
            _exitRequested = true;
            Close();
        };
        menu.Items.Add(showItem);
        menu.Items.Add(calibrateItem);
        menu.Items.Add(exitItem);
        menu.Closed += (_, _) => _trayService.CompleteContextMenu();
        _trayService.PrepareForContextMenu();
        menu.IsOpen = true;
    }

    private void RefreshReadouts()
    {
        if (!IsVisible)
            return;

        MotionData m = _sensorService.GetProcessedMotionData();
        AccXText.Text = m.AccX.ToString("F3");
        AccYText.Text = m.AccY.ToString("F3");
        AccZText.Text = m.AccZ.ToString("F3");
        GyroPitchText.Text = m.GyroPitch.ToString("F1");
        GyroYawText.Text = m.GyroYaw.ToString("F1");
        GyroRollText.Text = m.GyroRoll.ToString("F1");
        TiltText.Text = $"{MotionMath.TiltDegrees(m):F1}°";

        GyroBias bias = _sensorService.CurrentBias;
        BiasText.Text = $"{bias.BiasX:F2} {bias.BiasY:F2} {bias.BiasZ:F2}";
        SensorText.Text = $"{(_sensorService.IsGyroAvailable ? "gyro" : "no gyro")} / {(_sensorService.IsAccelerometerAvailable ? "accel" : "no accel")} / {_udpServer.TotalPacketsSent}";

        StatusText.Text = _sensorService.IsCalibrating
            ? $"Calibrating... {_sensorService.CalibrationProgressPercent}% - keep the device still"
            : $"Streaming DSU on UDP {_udpServer.Port} - {_udpServer.GetActiveClients().Count} client(s)";
    }

    private async System.Threading.Tasks.Task CalibrateAsync()
    {
        CalibrateButton.IsEnabled = false;
        try
        {
            await _sensorService.CalibrateAsync(_cts.Token);
            GyroBias bias = _sensorService.CurrentBias;
            _settings.BiasX = bias.BiasX;
            _settings.BiasY = bias.BiasY;
            _settings.BiasZ = bias.BiasZ;
            _settings.Save();
        }
        catch (OperationCanceledException)
        {
            // Window closing
        }
        finally
        {
            CalibrateButton.IsEnabled = true;
        }
    }

    private async void CalibrateButton_Click(object sender, RoutedEventArgs e) => await CalibrateAsync();

    private void StartWithWindowsCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = StartWithWindowsCheck.IsChecked == true;
        if (!StartupManager.SetStartup(enable))
            StartWithWindowsCheck.IsChecked = !enable;
        else
        {
            _settings.StartWithWindows = enable;
            _settings.Save();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exitRequested && _settings.CloseToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        _uiTimer.Stop();
        _cts.Cancel();
        _trayService.Dispose();
        _udpServer.Dispose();
        _sensorService.Dispose();
        base.OnClosing(e);
    }
}
