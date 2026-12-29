using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Windows.ApplicationModel.Activation;

namespace Probe;

public sealed partial class App : Application
{
    private static DispatcherQueue? _ui;
    private readonly Activation _started;
    private TaskbarIcon? _tray;

    internal App(Activation started)
    {
        _started = started;
        InitializeComponent();
        UnhandledException += (_, e) => Log.Write($"unhandled: {e.Exception}");
    }

    public static new App Current => (App)Application.Current;

    public List<MainWindow> Windows { get; } = [];

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        _ui = DispatcherQueue.GetForCurrentThread();
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown; // Stay in the tray without windows.
        AppInstance.GetCurrent().Activated += (_, e) =>
        {
            // Copy before returning: the arguments live in the process that was launched second,
            // which exits as soon as this handler is done. Reading them later crashes the app.
            var activation = Activation.From(e);
            _ui.TryEnqueue(() => Activate(activation, redirected: true));
        };
        CreateTrayIcon();
        Activate(_started, redirected: false);
    }

    public MainWindow OpenWindow()
    {
        var window = new MainWindow();
        Windows.Add(window);
        window.Closed += (_, _) =>
        {
            Windows.Remove(window);
            Log.Write($"window closed, {Windows.Count} left, still running in the tray");
        };
        window.Activate();
        Log.Write($"window opened, {Windows.Count} open, UI thread {Environment.CurrentManagedThreadId}");
        return window;
    }

    /// <summary>Runs on a background thread.</summary>
    public static void OnToast(AppNotificationActivatedEventArgs e) => LogToast(e.Argument, Activation.ReplyIn(e));

    private static void LogToast(string arguments, string? reply) => Log.Write($"toast answered: arguments '{arguments}', reply '{reply}'");

    private void Activate(Activation e, bool redirected)
    {
        var how = redirected ? "redirected to this process" : "started this process";
        Log.Write($"{e.Kind} {how} {e.Link} {e.ToastArguments}");
        if (e.ToastArguments is not null) LogToast(e.ToastArguments, e.ToastReply);
        if (e.Link?.Host == "selftest")
        {
            if (Windows.Count == 0) OpenWindow();
            _ = SelfTest.RunAsync(e.Link.AbsolutePath.Trim('/'));
        }
        // Starting with Windows shows only the tray icon.
        if (e.Kind == ExtendedActivationKind.StartupTask) return;
        if (Windows.Count == 0) OpenWindow();
        else Windows[^1].Activate();
    }

    private void CreateTrayIcon()
    {
        var open = new XamlUICommand();
        open.ExecuteRequested += (_, _) => OpenWindow();
        var exit = new XamlUICommand();
        exit.ExecuteRequested += (_, _) => Quit();
        _tray = new TaskbarIcon
        {
            ToolTipText = "MySuite Probe",
            IconSource = new GeneratedIconSource { Text = "P", Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.DodgerBlue) },
            LeftClickCommand = open,
            NoLeftClickDelay = true,
            ContextFlyout = new MenuFlyout
            {
                Items =
                {
                    new MenuFlyoutItem { Text = "Open a window", Command = open },
                    new MenuFlyoutItem { Text = "Quit", Command = exit },
                },
            },
        };
        _tray.ForceCreate();
        Log.Write($"tray icon created: {_tray.IsCreated}");
    }

    public void Quit()
    {
        Log.Write("quit");
        _tray?.Dispose();
        Exit();
    }
}

/// <summary>Why the app was started or called, copied out of the Windows objects.</summary>
internal sealed record Activation(ExtendedActivationKind Kind, Uri? Link, string? ToastArguments, string? ToastReply)
{
    public static Activation From(AppActivationArguments e)
    {
        var toast = e.Data as AppNotificationActivatedEventArgs;
        return new(e.Kind, (e.Data as IProtocolActivatedEventArgs)?.Uri, toast?.Argument, toast is null ? null : ReplyIn(toast));
    }

    public static string? ReplyIn(AppNotificationActivatedEventArgs e) => e.UserInput.TryGetValue("reply", out var text) ? text : null;
}
