using System.Text.Json.Nodes;

namespace MySuite.Sync;

/// <summary>JSON merge patch (RFC 7396), the format of Google's patch calls: null clears a field.</summary>
public static class JsonMerge
{
    /// <summary>Applies a patch to an item.</summary>
    public static string Apply(string item, string patch) => Merge(item, patch, keepNulls: false);

    /// <summary>Joins two patches into one with the same effect as sending both in order.</summary>
    public static string Combine(string first, string second) => Merge(first, second, keepNulls: true);

    private static string Merge(string target, string patch, bool keepNulls)
    {
        var result = JsonNode.Parse(target)!.AsObject();
        Merge(result, JsonNode.Parse(patch)!.AsObject(), keepNulls);
        return result.ToJsonString();
    }

    private static void Merge(JsonObject target, JsonObject patch, bool keepNulls)
    {
        foreach (var (name, value) in patch)
        {
            if (value is JsonObject change)
            {
                if (target[name] is not JsonObject existing) target[name] = existing = [];
                Merge(existing, change, keepNulls);
            }
            else if (value is null && !keepNulls)
            {
                target.Remove(name);
            }
            else
            {
                target[name] = value?.DeepClone();
            }
        }
    }
}
