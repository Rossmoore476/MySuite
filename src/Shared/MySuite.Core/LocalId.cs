namespace MySuite.Core;

/// <summary>Temporary IDs for items created offline, replaced once Google returns the real one.</summary>
public static class LocalId
{
    public const string Prefix = "local-";

    public static string New() => Prefix + Guid.NewGuid().ToString("N");

    public static bool IsLocal(string id) => id.StartsWith(Prefix, StringComparison.Ordinal);
}
