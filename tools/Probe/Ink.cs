using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace Probe;

/// <summary>Turns collected points into text with Windows' handwriting recognizer.</summary>
internal static class Ink
{
    public static async Task<string> RecognizeAsync(IEnumerable<IReadOnlyList<Point>> strokes)
    {
        var builder = new InkStrokeBuilder();
        var container = new InkStrokeContainer();
        Log.Write("ink: objects created");
        foreach (var points in strokes.Where(s => s.Count > 1)) container.AddStroke(builder.CreateStroke(points));
        if (container.GetStrokes().Count == 0) return "";
        Log.Write("ink: strokes added");
        var results = await new InkRecognizerContainer().RecognizeAsync(container, InkRecognitionTarget.All);
        return string.Join(' ', results.Select(r => r.GetTextCandidates()[0]));
    }
}
