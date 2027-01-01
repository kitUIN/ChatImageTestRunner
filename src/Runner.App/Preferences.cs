using System.Text.Json;

namespace Runner.App;

public sealed class Preferences
{
    public string Role { get; set; } = "";
    public string Project { get; set; } = "";
    public string CompatManifest { get; set; } = "";
    public string CompatInventory { get; set; } = "";
    public string CompatIds { get; set; } = "";
    public string CompatBatchId { get; set; } = "";
    public string[] RecentProjects { get; set; } = [];
    public bool AllowClient { get; set; } = true;
    public bool AllowServer { get; set; }
    public bool AllowNetwork { get; set; }
    public string Name { get; set; } = Environment.MachineName;
    public string ListenUrl { get; set; } = "https://127.0.0.1:7443";
    public bool LocalEnabled { get; set; } = true;
    public bool Paused { get; set; }
    public int MemoryMb { get; set; } = 4096;
    public int Theme { get; set; }
    public int Accent { get; set; }
    public bool English { get; set; }
    public bool ReduceMotion { get; set; }
    public string? FirewallRuntime { get; set; }

    public void RememberProject(string path)
    {
        Project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        RecentProjects = RecentProjects.Prepend(Project)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Take(12).ToArray();
    }

    public static Preferences Load(string dataDir)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(dataDir, "desktop.json"))) ?? new();
            settings.MemoryMb = Math.Clamp(settings.MemoryMb, 1024, 65536);
            settings.Theme = Math.Clamp(settings.Theme, 0, 2);
            settings.Accent = Math.Clamp(settings.Accent, 0, 3);
            settings.RecentProjects = (settings.RecentProjects ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p)).Take(12).ToArray();
            if (!string.IsNullOrWhiteSpace(settings.Project) && Path.IsPathFullyQualified(settings.Project))
                settings.RememberProject(settings.Project);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // A missing or unreadable settings file should keep remote access off.
            return new();
        }
    }

    public void Save(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, "desktop.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this));
        File.Move(temp, path, true);
    }
}
