using System.Text.Json;

namespace AccessDeck.Config;

public sealed record TrackedUser(string Id, string UserPrincipalName, string DisplayName);

public sealed record TrackedApp(string AppId, string DisplayName);

/// <summary>
/// Per-user local state (%LOCALAPPDATA%\AccessDeck, or $ACCESSDECK_HOME): TAP users and apps tracked in the cockpit,
/// persisted sign-in records and an optional user-level accessdeck.json. Never contains TAP codes or tokens.
/// </summary>
public sealed class AppState
{
    public const string HomeVariable = "ACCESSDECK_HOME";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public List<TrackedUser> TrackedTapUsers { get; set; } = [];

    public List<TrackedApp> TrackedApps { get; set; } = [];

    public static string Directory
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable(HomeVariable);
            if (string.IsNullOrEmpty(dir))
            {
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                dir = Path.Combine(appData, "AccessDeck");
                MigrateLegacy(Path.Combine(appData, "AutoPim"), dir);
            }
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Copies state from the pre-rename folder (%LOCALAPPDATA%\AutoPim) on first use.</summary>
    private static void MigrateLegacy(string legacy, string dir)
    {
        if (System.IO.Directory.Exists(dir) || !System.IO.Directory.Exists(legacy)) return;
        System.IO.Directory.CreateDirectory(dir);
        foreach (var file in System.IO.Directory.GetFiles(legacy, "*.json"))
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: false);
    }

    private static string FilePath(string tenantId) => Path.Combine(Directory, $"state-{tenantId}.json");

    public static AppState Load(string tenantId)
    {
        try
        {
            var path = FilePath(tenantId);
            return File.Exists(path) ? JsonSerializer.Deserialize<AppState>(File.ReadAllText(path), JsonOptions) ?? new() : new();
        }
        catch (JsonException) { return new(); }
    }

    /// <summary>Adds users not yet tracked (matched by object id or UPN, case-insensitive); returns the added users.</summary>
    public List<TrackedUser> Track(IEnumerable<TrackedUser> users)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in TrackedTapUsers) { known.Add(u.Id); known.Add(u.UserPrincipalName); }
        var added = new List<TrackedUser>();
        foreach (var u in users)
        {
            if (known.Contains(u.Id) || (u.UserPrincipalName.Length > 0 && known.Contains(u.UserPrincipalName))) continue;
            known.Add(u.Id);
            known.Add(u.UserPrincipalName);
            added.Add(u);
        }
        TrackedTapUsers.AddRange(added);
        return added;
    }

    public void Save(string tenantId) => File.WriteAllText(FilePath(tenantId), JsonSerializer.Serialize(this, JsonOptions));
}
