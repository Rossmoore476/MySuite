namespace MySuite.Sync;

internal static class Backoff
{
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(5);

    /// <summary>2 seconds after the first failure, doubling up to 5 minutes.</summary>
    public static TimeSpan After(int failures) =>
        failures >= 9 ? Longest : TimeSpan.FromSeconds(Math.Min(Longest.TotalSeconds, Math.Pow(2, Math.Max(1, failures))));
}
