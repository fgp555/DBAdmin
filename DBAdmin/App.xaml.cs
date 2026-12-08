using System.Globalization;
using System.Security.Principal;
using System.Threading;
using System.Windows;

namespace DBAdmin;

public partial class App : Application
{
    private Mutex? instanceMutex;
    private EventWaitHandle? activationEvent;
    private RegisteredWaitHandle? activationRegistration;
    private bool ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var instanceName = $@"Local\DBAdmin.{identity.User!.Value}";
        activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Activate");
        instanceMutex = new Mutex(false, instanceName);

        try { ownsMutex = instanceMutex.WaitOne(0); }
        catch (AbandonedMutexException) { ownsMutex = true; }

        if (!ownsMutex)
        {
            activationEvent.Set();
            Shutdown();
            return;
        }

        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        base.OnStartup(e);
        MainWindow = new MainWindow();
        MainWindow.Show();
        activationRegistration = ThreadPool.RegisterWaitForSingleObject(activationEvent,
            (_, _) => Dispatcher.BeginInvoke(ActivateMainWindow), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private void ActivateMainWindow()
    {
        if (MainWindow is not { } window || !window.IsVisible)
            return;

        if (window.WindowState == WindowState.Minimized)
            SystemCommands.RestoreWindow(window);
        window.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { base.OnExit(e); }
        finally
        {
            activationRegistration?.Unregister(null);
            activationEvent?.Dispose();
            if (ownsMutex)
                instanceMutex!.ReleaseMutex();
            instanceMutex?.Dispose();
        }
    }
}
