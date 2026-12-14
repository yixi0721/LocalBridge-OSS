using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace LocalBridge.Windows;

public partial class App : Application
{
    private WindowsActivation? _activation;
    private MainWindow? _window;
    private WindowsTray? _tray;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--preview"])
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            MainWindow = new MainWindow();
            MainWindow.Show();
            return;
        }

        if (!WindowsActivation.TryParse(e.Args, out var paths, out var background))
        {
            Shutdown(2);
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _activation = WindowsActivation.Open();
        if (!_activation.IsPrimary)
        {
            if (!background && !await _activation.ForwardAsync(paths))
            {
                // The primary may have exited while Explorer was launching this process.
                _activation.Dispose();
                _activation = WindowsActivation.Open();
                if (!_activation.IsPrimary)
                {
                    Shutdown(1);
                    return;
                }
            }
            else
            {
                Shutdown();
                return;
            }
        }

        _window = new MainWindow();
        MainWindow = _window;
        _window.Closing += OnWindowClosing;
        _tray = new WindowsTray(_window, () => ActivateWindow([]), ExitClient);
        _activation.Listen(request => Dispatcher.InvokeAsync(() => ActivateWindow(request), DispatcherPriority.Normal).Task);
        if (background) _window.StartInTray();
        else ActivateWindow(paths);
    }

    private bool ActivateWindow(string[] paths)
    {
        if (_exiting || _window is not { } window) return false;
        if (paths.Length != 0) return window.SendFromExplorer(paths);
        window.Reveal();
        return true;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        e.Cancel = true;
        Dispatcher.InvokeAsync(() => { if (!_exiting) _window?.RequestWindowClose(ExitClient); });
    }

    private async void ExitClient()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            if (_window is { } window) await window.StopClientAsync();
        }
        finally { Shutdown(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _activation?.Dispose();
        base.OnExit(e);
    }
}
