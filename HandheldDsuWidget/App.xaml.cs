using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using HandheldDsuServer.Models;
using HandheldDsuServer.Services;

namespace HandheldDsuWidget;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\LegionGo2GyroDsu_SingleInstanceMutex";
    private const string ActivateWindowEventName = @"Local\LegionGo2GyroDsu_ActivateEvent";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Software rendering avoids game overlays hooking a D3D swapchain of this small utility window.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };

        try
        {
            _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
            _ownsMutex = createdNew;
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateWindowEventName);

            if (!createdNew)
            {
                // Already running (probably in the tray): wake it up and exit
                _activateEvent.Set();
                Shutdown(0);
                return;
            }

            bool startMinimized = e.Args.Any(a =>
                string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "-m", StringComparison.OrdinalIgnoreCase));

            var window = new MainWindow();
            MainWindow = window;

            _ = Task.Run(() =>
            {
                while (_activateEvent.WaitOne())
                {
                    Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowFromTray());
                }
            });

            if (startMinimized)
            {
                window.ShowActivated = false;
                window.WindowState = WindowState.Minimized;
                window.Show();
                window.HideToTray();
            }
            else
            {
                window.Show();
                window.Activate();
            }
        }
        catch (Exception ex)
        {
            LogCrash("OnStartup", ex);
            Shutdown(1);
        }
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppSettings.DataDirectoryPath, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}]{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Ignore logging failures
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _activateEvent?.Dispose();
            if (_ownsMutex)
                _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
        }
        catch
        {
            // Ignore cleanup errors
        }

        base.OnExit(e);
    }
}
