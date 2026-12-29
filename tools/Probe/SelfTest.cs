using Windows.ApplicationModel;
using Windows.Foundation;

namespace Probe;

/// <summary>
/// The parts of the checklist that need nobody at the PC. Started by mysuiteprobe://selftest, or with one
/// check's name after it (mysuiteprobe://selftest/ink), so a crash can be pinned to that check.
/// </summary>
internal static class SelfTest
{
    public static async Task RunAsync(string only)
    {
        await TryAsync("windows", () =>
        {
            var first = App.Current.Windows[0];
            var second = App.Current.OpenWindow();
            return Task.FromResult($"{App.Current.Windows.Count} windows, same UI thread: {first.DispatcherQueue == second.DispatcherQueue}");
        });
        await TryAsync("ink", async () => $"read '{await Ink.RecognizeAsync(HandwrittenHi())}' from strokes spelling 'HI'");
        await TryAsync("ink-background", async () => $"read '{await Task.Run(() => Ink.RecognizeAsync(HandwrittenHi()))}' off the UI thread");
        await TryAsync("startup", async () => $"state {(await StartupTask.GetAsync("ProbeStartup")).State}");
        await TryAsync("toast", () => { Toasts.ShowReply(); return Task.FromResult("sent to Windows"); });
        await TryAsync("scheduled", () => { Toasts.Schedule(TimeSpan.FromSeconds(20)); return Task.FromResult("accepted by Windows"); });
        await TryAsync("webview", App.Current.Windows[0].CheckWebViewAsync);
        Log.Write("selftest finished");

        async Task TryAsync(string name, Func<Task<string>> check)
        {
            if (only != "" && only != name) return;
            Log.Write($"selftest {name}: starting");
            try
            {
                Log.Write($"selftest {name}: {await check()}");
            }
            catch (Exception e)
            {
                Log.Write($"selftest {name}: FAILED {e.GetType().Name} 0x{e.HResult:X8} {e.Message}");
            }
        }
    }

    private static IReadOnlyList<Point>[] HandwrittenHi() =>
    [
        Line(100, 100, 100, 220), Line(170, 100, 170, 220), Line(100, 160, 170, 160), // H
        Line(230, 100, 230, 220), Line(210, 100, 250, 100), Line(210, 220, 250, 220), // I
    ];

    private static List<Point> Line(double x1, double y1, double x2, double y2) =>
        [.. Enumerable.Range(0, 25).Select(i => new Point(x1 + (x2 - x1) * i / 24, y1 + (y2 - y1) * i / 24))];
}
