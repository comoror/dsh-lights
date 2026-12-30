using System.Threading;
using System.Windows;

namespace DshLights;

public partial class App : Application
{
    private Mutex? _instanceLock;
    private bool _ownsLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        // One strip per desktop: a second instance would fight for port 17800
        // and silently serve nothing. After a self-update the predecessor is
        // still alive for a moment, so that case waits instead of exiting.
        var afterUpdate = Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals("--after-update", StringComparison.OrdinalIgnoreCase));

        var configuredPort = Environment.GetEnvironmentVariable("DSH_LIGHTS_PORT");
        var instanceName = string.IsNullOrEmpty(configuredPort)
            ? @"Local\DshLights.SingleInstance"
            : $@"Local\DshLights.SingleInstance.{configuredPort}";
        _instanceLock = new Mutex(false, instanceName);
        _ownsLock = afterUpdate
            ? _instanceLock.WaitOne(TimeSpan.FromSeconds(12))
            : _instanceLock.WaitOne(0);

        if (!_ownsLock)
        {
            // Drop the StartupUri first, otherwise WPF still builds the window
            // before the shutdown request lands.
            StartupUri = null;
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsLock)
        {
            try { _instanceLock?.ReleaseMutex(); } catch { /* already gone */ }
        }
        _instanceLock?.Dispose();
        base.OnExit(e);
    }
}
