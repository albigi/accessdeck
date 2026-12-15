using System.Text.Json;
using System.Text.Json.Nodes;
using AccessDeck.Auth;
using AccessDeck.Http;

namespace AccessDeck.Config;

public sealed class RoleDefaults
{
    public string Justification { get; set; } = "PIM activation via AccessDeck";
    public double DurationHours { get; set; } = 8;
    public string? TicketNumber { get; set; }
    public string? TicketSystem { get; set; }
}

/// <summary>A role listed in the config; listed roles are shown as favorites (★) and can be bulk-selected.</summary>
public sealed record FavoriteRole(string Role, string? DirectoryScopeId = null, string? Subscription = null, string? Scope = null);

public sealed class TapDefaults
{
    public double LifetimeHours { get; set; } = 8;
    public bool UsableOnce { get; set; }
}

/// <summary>
/// accessdeck.json (or pim-config.json, shared with the PowerShell scripts) merged with command-line options and
/// ACCESSDECK_* environment variables; see <see cref="Options"/> for the precedence.
/// </summary>
public sealed class AppConfig
{
    public const string FileName = "accessdeck.json";
    public const string LegacyFileName = "pim-config.json";

    public string TenantId { get; set; } = "";
    public string? UserPrincipalName { get; set; }
    public AuthMode Auth { get; set; } = AuthMode.Broker;
    /// <summary>"azure": false skips Azure Resource Manager (directory roles and TAPs only).</summary>
    public bool Azure { get; set; } = true;
    public StartTab StartTab { get; set; } = StartTab.Pim;
    /// <summary>"updateCheck": false stops the periodic check for a newer GitHub release.</summary>
    public bool UpdateCheck { get; set; } = true;
    public RoleDefaults Defaults { get; set; } = new();
    public List<FavoriteRole> EntraFavorites { get; } = [];
    public List<FavoriteRole> AzureFavorites { get; } = [];
    public TapDefaults Tap { get; set; } = new();
    /// <summary>"tap.users": users tracked on the TAP tab at every start (UPN strings or {userPrincipalName, displayName, id}).</summary>
    public List<TrackedUser> TapUsers { get; } = [];
    public string? SourcePath { get; set; }

    /// <summary>Loads the config file found for <paramref name="o"/> (unless --no-config) and applies the options on top.</summary>
    public static AppConfig Resolve(Options o)
    {
        AppConfig cfg;
        if (o.NoConfig) cfg = new AppConfig();
        else if (Find(o.ConfigPath) is { } path) cfg = Load(path);
        else if (!string.IsNullOrEmpty(o.ConfigPath)) throw new OptionsException($"Config file '{o.ConfigPath}' not found.");
        else cfg = new AppConfig();
        cfg.Apply(o);
        return cfg;
    }

    /// <summary>Overrides file settings with options; favorite roles and tracked users are added to the file's lists.</summary>
    public void Apply(Options o)
    {
        if (!string.IsNullOrWhiteSpace(o.TenantId)) TenantId = o.TenantId.Trim();
        if (!string.IsNullOrWhiteSpace(o.Account)) UserPrincipalName = o.Account.Trim();
        if (o.Auth is { } auth) Auth = auth;
        if (o.Azure is { } azure) Azure = azure;
        if (o.Tab is { } tab) StartTab = tab;
        if (o.UpdateCheck is { } updateCheck) UpdateCheck = updateCheck;
        if (o.Justification is { } j) Defaults.Justification = j;
        if (o.DurationHours is { } d) Defaults.DurationHours = d;
        if (o.TicketNumber is { } tn) Defaults.TicketNumber = tn;
        if (o.TicketSystem is { } ts) Defaults.TicketSystem = ts;
        if (o.TapLifetimeHours is { } tl) Tap.LifetimeHours = tl;
        if (o.TapUsableOnce is { } once) Tap.UsableOnce = once;
        foreach (var r in o.EntraRoles.Where(r => !EntraFavorites.Any(f => f.Role.Equals(r.Role, StringComparison.OrdinalIgnoreCase)))) EntraFavorites.Add(r);
        foreach (var r in o.AzureRoles.Where(r => !AzureFavorites.Contains(r))) AzureFavorites.Add(r);
        foreach (var u in o.TapUsers.Select(u => u.Trim()).Where(u => u.Length > 0))
            if (!TapUsers.Any(t => t.UserPrincipalName.Equals(u, StringComparison.OrdinalIgnoreCase))) TapUsers.Add(new TrackedUser(u, u, u));
    }

    public static AppConfig Load(string path)
    {
        var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new InvalidDataException($"Config file '{path}' is empty.");

        var cfg = new AppConfig
        {
            SourcePath = Path.GetFullPath(path),
            TenantId = root.Str("tenantId") ?? "",
            UserPrincipalName = root.Str("userPrincipalName"),
        };
        if (root.Str("auth") is { } auth)
            cfg.Auth = Enum.TryParse<AuthMode>(auth, ignoreCase: true, out var m) ? m : throw new InvalidDataException($"Config 'auth': unknown mode '{auth}'.");
        cfg.Azure = root.Bool("azure") ?? cfg.Azure;
        cfg.UpdateCheck = root.Bool("updateCheck") ?? cfg.UpdateCheck;
        if (root.Str("startTab") is { } tab)
            cfg.StartTab = Enum.TryParse<StartTab>(tab, ignoreCase: true, out var startTab) && Enum.IsDefined(startTab) ? startTab : throw new InvalidDataException($"Config 'startTab': unknown tab '{tab}'.");

        var d = root.At("defaults");
        cfg.Defaults.Justification = d.Str("justification") ?? cfg.Defaults.Justification;
        cfg.Defaults.DurationHours = ParseDouble(d.Str("durationHours")) ?? cfg.Defaults.DurationHours;
        cfg.Defaults.TicketNumber = d.Str("ticketNumber");
        cfg.Defaults.TicketSystem = d.Str("ticketSystem");

        foreach (var e in root.Items("entraRoles"))
        {
            if (e is JsonValue v && v.TryGetValue<string>(out var name)) cfg.EntraFavorites.Add(new FavoriteRole(name, "/"));
            else if (e.Str("role") is { } role && e.Bool("enabled") != false)
                cfg.EntraFavorites.Add(new FavoriteRole(role, e.Str("directoryScopeId") ?? "/"));
        }
        foreach (var e in root.Items("azureRoles"))
        {
            if (e.Str("role") is { } role && e.Bool("enabled") != false)
                cfg.AzureFavorites.Add(new FavoriteRole(role, Subscription: e.Str("subscription"), Scope: e.Str("scope")?.TrimEnd('/')));
        }

        var t = root.At("tap");
        cfg.Tap.LifetimeHours = ParseDouble(t.Str("lifetimeHours")) ?? cfg.Tap.LifetimeHours;
        cfg.Tap.UsableOnce = t.Bool("usableOnce") ?? cfg.Tap.UsableOnce;
        foreach (var u in t.Items("users"))
        {
            if (u is JsonValue v && v.TryGetValue<string>(out var upn) && upn.Trim() is { Length: > 0 } s)
                cfg.TapUsers.Add(new TrackedUser(s, s, s));
            else if ((u.Str("userPrincipalName") ?? u.Str("id")) is { Length: > 0 } key)
            {
                var name = u.Str("userPrincipalName") ?? key;
                cfg.TapUsers.Add(new TrackedUser(u.Str("id") ?? name, name, u.Str("displayName") ?? name));
            }
        }
        return cfg;
    }

    /// <summary>
    /// Writes <paramref name="users"/> to "tap.users" of the config at <paramref name="path"/>, replacing the previous list
    /// and keeping every other setting. Creates the file (with <paramref name="tenantId"/>) if it does not exist.
    /// </summary>
    public static void SaveTapUsers(string path, IEnumerable<TrackedUser> users, string tenantId)
    {
        JsonObject root;
        if (File.Exists(path))
        {
            root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject ?? throw new InvalidDataException($"Config file '{path}' is not a JSON object.");
        }
        else
        {
            root = new JsonObject { ["tenantId"] = tenantId };
            if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } dir) Directory.CreateDirectory(dir);
        }

        if (root["tap"] is not JsonObject tap) root["tap"] = tap = new JsonObject();
        var list = new JsonArray();
        foreach (var u in users)
        {
            var item = new JsonObject { ["userPrincipalName"] = u.UserPrincipalName };
            if (u.DisplayName.Length > 0 && u.DisplayName != u.UserPrincipalName) item["displayName"] = u.DisplayName;
            if (Guid.TryParse(u.Id, out _)) item["id"] = u.Id;
            list.Add(item);
        }
        tap["users"] = list;

        var json = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        File.WriteAllText(path, json + Environment.NewLine);
    }

    /// <summary>
    /// Explicit path, else accessdeck.json (then pim-config.json) in the current directory, next to the executable, or in a
    /// parent of either, else accessdeck.json in the AccessDeck home folder.
    /// </summary>
    public static string? Find(string? explicitPath)
    {
        if (!string.IsNullOrEmpty(explicitPath)) return File.Exists(explicitPath) ? explicitPath : null;
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                foreach (var name in new[] { FileName, LegacyFileName })
                {
                    var candidate = Path.Combine(dir.FullName, name);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        var user = Path.Combine(AppState.Directory, FileName);
        return File.Exists(user) ? user : null;
    }

    private static double? ParseDouble(string? s)
        => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
}
