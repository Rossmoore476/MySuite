namespace MySuite.Core.Tests;

public sealed class SettingsFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mysuite-").FullName;

    public enum Theme { System, Dark }

    public sealed record Settings
    {
        public Theme Theme { get; init; }
        public bool KeepInTray { get; init; } = true;
        public List<string> Pinned { get; init; } = [];
    }

    private string FilePath => Path.Combine(_folder, "nested", "settings.json");

    [Fact]
    public void Missing_file_gives_defaults() => Assert.True(new SettingsFile<Settings>(FilePath).Load().KeepInTray);

    [Fact]
    public void Settings_round_trip_and_leave_no_temporary_files()
    {
        new SettingsFile<Settings>(FilePath).Save(new() { Pinned = ["old"] });
        new SettingsFile<Settings>(FilePath).Save(new() { Theme = Theme.Dark, KeepInTray = false, Pinned = ["é", "b"] });

        var loaded = new SettingsFile<Settings>(FilePath).Load();
        Assert.Equal(Theme.Dark, loaded.Theme);
        Assert.False(loaded.KeepInTray);
        Assert.Equal(["é", "b"], loaded.Pinned);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [Fact]
    public void Damaged_file_is_set_aside_and_defaults_are_used()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "{ \"theme\": ");

        Assert.Equal(Theme.System, new SettingsFile<Settings>(FilePath).Load().Theme);
        Assert.Equal("{ \"theme\": ", File.ReadAllText(FilePath + ".bad"));
    }

    [Fact]
    public void Account_text_never_contains_the_email() =>
        Assert.DoesNotContain("@", new Account(new("1"), "a@example.com", "A").ToString());

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
