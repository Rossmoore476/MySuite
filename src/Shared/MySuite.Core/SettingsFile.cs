using System.Text.Json;
using System.Text.Json.Serialization;

namespace MySuite.Core;

/// <summary>Settings that stay on this PC, kept as one small JSON file.</summary>
public sealed class SettingsFile<T>(string path) where T : class, new()
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Lock _lock = new();

    /// <summary>
    /// Reads the settings, or returns defaults if there are none yet. An unreadable file is kept as
    /// "&lt;name&gt;.bad" and replaced by defaults, so a damaged file can't stop an app from starting.
    /// </summary>
    public T Load()
    {
        lock (_lock)
        {
            if (!File.Exists(path)) return new T();
            try
            {
                return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Options) ?? new T();
            }
            catch (JsonException)
            {
                File.Move(path, path + ".bad", overwrite: true);
                return new T();
            }
        }
    }

    public void Save(T settings)
    {
        lock (_lock) AtomicFile.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(settings, Options));
    }
}
