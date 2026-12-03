using System.Threading;
using System.Windows;

namespace DshLights;

public partial class App : Application
{
    private Mutex? _instanceLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        // One strip per desktop: a second instance would fight for port 17800
        // and silently serve nothing.
        _instanceLock = new Mutex(true, @"Local\DshLights.SingleInstance", out var isFirst);
        if (!isFirst)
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
        _instanceLock?.Dispose();
        base.OnExit(e);
    }
}
