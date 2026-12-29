using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace Probe;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var main = AppInstance.FindOrRegisterForKey("main");
        if (!main.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            Log.Write($"second launch ({activation.Kind}) handed to process {main.ProcessId}");
            Task.Run(() => main.RedirectActivationToAsync(activation).AsTask()).Wait();
            return;
        }

        // Only the main instance may register, and before it asks why it was started;
        // otherwise a click on a toast wouldn't be recognized.
        AppNotificationManager.Default.NotificationInvoked += (_, e) => App.OnToast(e);
        AppNotificationManager.Default.Register();
        var started = Activation.From(AppInstance.GetCurrent().GetActivatedEventArgs());

        Application.Start(callback =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App(started);
        });
        AppNotificationManager.Default.Unregister();
    }
}

/// <summary>Everything that happens, in the app's LocalState\probe.log, so checks can be read back afterwards.</summary>
internal static class Log
{
    private static readonly Lock Gate = new();

    public static string FilePath { get; } = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "probe.log");

    public static event Action<string>? Written;

    public static void Write(string text)
    {
        var line = $"{DateTime.Now:HH:mm:ss} [{Environment.ProcessId}] {text}";
        lock (Gate) File.AppendAllText(FilePath, line + Environment.NewLine);
        Written?.Invoke(line);
    }
}
