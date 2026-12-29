using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace Probe;

public sealed partial class MainWindow : Window
{
    private const string WritingPage =
        "<body style='font:18px Segoe UI;margin:12px'><textarea id='t' style='width:95%;height:120px;font:inherit' placeholder='Write here with the pen'></textarea>";

    private sealed record Check(string Name, string Steps, string? Button = null, Func<Task>? Run = null);

    // One set of answers, whichever window they're given in.
    private static readonly Dictionary<string, string> Results = [];

    private readonly List<List<Point>> _strokes = [];
    private readonly List<Check> _checks;
    private Polyline? _drawing;

    public MainWindow()
    {
        InitializeComponent();
        _checks =
        [
            new("Single instance", "Start MySuite Probe again from the Start menu. This window comes to the front and no second tray icon appears."),
            new("Link", "Press Win+R and run mysuiteprobe://hello. The log below shows the link."),
            new("Startup task", "Press the button, sign out of Windows and in again. The tray icon appears without a window.", "Turn on", TurnOnStartupAsync),
            new("Toast with reply", "Press the button, type in the toast and press Send. The log shows your text.", "Show toast", () => Run(Toasts.ShowReply)),
            new("Scheduled toast", "Press the button; the app quits. After 2 minutes a toast appears, and clicking it starts the app.", "Schedule and quit",
                () => Run(() => { Toasts.Schedule(TimeSpan.FromMinutes(2)); App.Current.Quit(); })),
            new("Tray icon", "Close every window. The tray icon stays; clicking it opens a window and its right-click menu works."),
            new("Two windows", "Press the button. Both windows respond, and closing one leaves the other working.", "Open another", () => Run(() => App.Current.OpenWindow())),
            new("Handwriting recognizer", "Write a word with the pen in the writing area and press Read my handwriting."),
            new("Pen in WebView2", "Write with the pen directly in the web text area. The writing turns into typed text."),
        ];
        foreach (var check in _checks) Checks.Children.Add(Row(check));

        Log.Written += OnLog;
        Closed += (_, _) => Log.Written -= OnLog;
        _ = LoadWebAsync();
    }

    public async Task<string> CheckWebViewAsync()
    {
        await Web.EnsureCoreWebView2Async();
        var ready = "null";
        for (var i = 0; i < 50 && ready == "null"; i++)
        {
            await Task.Delay(100);
            ready = await Web.ExecuteScriptAsync("document.getElementById('t')?.tagName");
        }
        return $"runtime {Web.CoreWebView2.Environment.BrowserVersionString}, text area present: {ready != "null"}";
    }

    private async Task LoadWebAsync()
    {
        try
        {
            await Web.EnsureCoreWebView2Async();
            Web.NavigateToString(WritingPage);
        }
        catch (Exception e)
        {
            Log.Write($"WebView2 failed: {e.Message}");
        }
    }

    private UIElement Row(Check check)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = $"{_checks.IndexOf(check) + 1}. {check.Name}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = check.Steps, TextWrapping = TextWrapping.Wrap });
        row.Children.Add(text);

        if (check is { Button: { } label, Run: { } run })
        {
            var button = new Button { Content = label };
            button.Click += async (_, _) =>
            {
                try { await run(); } catch (Exception e) { Log.Write($"{check.Name} failed: {e.Message}"); }
            };
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
        }

        var result = new ComboBox { ItemsSource = new[] { "Not tested", "Pass", "Fail" }, SelectedItem = Results.GetValueOrDefault(check.Name, "Not tested"), MinWidth = 120 };
        AutomationProperties.SetName(result, $"Result of {check.Name}");
        result.SelectionChanged += (_, _) => Results[check.Name] = (string)result.SelectedItem;
        Grid.SetColumn(result, 2);
        row.Children.Add(result);
        return row;
    }

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private static async Task TurnOnStartupAsync()
    {
        var task = await StartupTask.GetAsync("ProbeStartup");
        Log.Write($"startup task: {await task.RequestEnableAsync()}");
    }

    private void OnCopyResults(object sender, RoutedEventArgs e)
    {
        var table = new StringBuilder();
        for (var i = 0; i < _checks.Count; i++)
            table.AppendLine($"| {i + 1} | {_checks[i].Name} | {Results.GetValueOrDefault(_checks[i].Name, "Not tested")} | |");
        var data = new DataPackage();
        data.SetText(table.ToString());
        Clipboard.SetContent(data);
        Clipboard.Flush();
        Log.Write("results copied");
    }

    private void OnPaperPressed(object sender, PointerRoutedEventArgs e)
    {
        Paper.CapturePointer(e.Pointer);
        _drawing = new Polyline { StrokeThickness = 3, Stroke = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"] };
        Paper.Children.Add(_drawing);
        _strokes.Add([]);
        AddPoint(e);
        Log.Write($"stroke started with {e.Pointer.PointerDeviceType}");
    }

    private void OnPaperMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drawing is not null) AddPoint(e);
    }

    private void OnPaperReleased(object sender, PointerRoutedEventArgs e)
    {
        _drawing = null;
        Paper.ReleasePointerCapture(e.Pointer);
    }

    private void AddPoint(PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Paper).Position;
        _drawing!.Points.Add(point);
        _strokes[^1].Add(point);
    }

    private async void OnRecognize(object sender, RoutedEventArgs e)
    {
        try
        {
            Recognized.Text = await Ink.RecognizeAsync(_strokes);
            Log.Write($"handwriting read as '{Recognized.Text}'");
        }
        catch (Exception error)
        {
            Log.Write($"handwriting failed: {error.Message}");
        }
    }

    private void OnClearPaper(object sender, RoutedEventArgs e)
    {
        _strokes.Clear();
        Paper.Children.Clear();
        Recognized.Text = "";
    }

    private void OnLog(string line) => DispatcherQueue.TryEnqueue(() => LogText.Text = line + Environment.NewLine + LogText.Text);
}
