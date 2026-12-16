using System.Globalization;
using System.Reflection;
using AccessDeck.Auth;

namespace AccessDeck.Config;

public enum StartTab { Pim, Tap, Consent }

/// <summary>Thrown for invalid command-line arguments or environment variables.</summary>
public sealed class OptionsException(string message) : Exception(message);

/// <summary>
/// Settings from the command line and ACCESSDECK_* environment variables. Null / empty means "not specified", so the
/// config file (then the built-in default) applies. Precedence: command line &gt; environment &gt; config file &gt; default.
/// </summary>
public sealed class Options
{
    public const string EnvPrefix = "ACCESSDECK_";

    public string? ConfigPath { get; set; }
    public bool NoConfig { get; set; }
    public string? TenantId { get; set; }
    public string? Account { get; set; }
    public AuthMode? Auth { get; set; }
    public string? Justification { get; set; }
    public double? DurationHours { get; set; }
    public string? TicketNumber { get; set; }
    public string? TicketSystem { get; set; }
    public List<FavoriteRole> EntraRoles { get; } = [];
    public List<FavoriteRole> AzureRoles { get; } = [];
    public double? TapLifetimeHours { get; set; }
    public bool? TapUsableOnce { get; set; }
    public List<string> TapUsers { get; } = [];
    public bool? Azure { get; set; }
    public StartTab? Tab { get; set; }
    public bool? UpdateCheck { get; set; }
    public string? Home { get; set; }
    public bool Demo { get; set; }
    public string? Driver { get; set; }
    public TimeSpan? ExitAfter { get; set; }
    public bool SignOut { get; set; }
    public bool Help { get; set; }
    public bool Version { get; set; }

    private sealed record Def(string Name, string? Short, string? Value, bool Env, bool Repeatable, Action<Options, string> Apply);

    private static readonly Def[] Defs =
    [
        new("config", "c", "path", true, false, (o, v) => o.ConfigPath = v),
        new("no-config", null, null, true, false, (o, v) => o.NoConfig = Flag(v)),
        new("tenant", "t", "id|domain", true, false, (o, v) => o.TenantId = v),
        new("account", "u", "upn", true, false, (o, v) => o.Account = v),
        new("auth", null, "mode", true, false, (o, v) => o.Auth = ParseAuth(v)),
        new("justification", "j", "text", true, false, (o, v) => o.Justification = v),
        new("duration", "d", "hours", true, false, (o, v) => o.DurationHours = Hours(v, "duration")),
        new("ticket", null, "number", true, false, (o, v) => o.TicketNumber = v),
        new("ticket-system", null, "name", true, false, (o, v) => o.TicketSystem = v),
        new("role", "r", "name", true, true, (o, v) => o.EntraRoles.Add(new FavoriteRole(v, "/"))),
        new("azure-role", "a", "role@scope", true, true, (o, v) => o.AzureRoles.Add(ParseAzureRole(v))),
        new("tap-lifetime", null, "hours", true, false, (o, v) => o.TapLifetimeHours = Hours(v, "tap-lifetime")),
        new("tap-once", null, null, true, false, (o, v) => o.TapUsableOnce = Flag(v)),
        new("tap-reusable", null, null, false, false, (o, v) => o.TapUsableOnce = !Flag(v)),
        new("tap-user", null, "upn", true, true, (o, v) => o.TapUsers.Add(v)),
        new("no-azure", null, null, true, false, (o, v) => o.Azure = !Flag(v)),
        new("tab", null, "pim|tap|consent", true, false, (o, v) => o.Tab = ParseTab(v)),
        new("no-update-check", null, null, true, false, (o, v) => o.UpdateCheck = !Flag(v)),
        new("home", null, "dir", false, false, (o, v) => o.Home = v),
        new("demo", null, null, true, false, (o, v) => o.Demo = Flag(v)),
        new("driver", null, "name", true, false, (o, v) => o.Driver = v),
        new("exit-after", null, "seconds", false, false, (o, v) => o.ExitAfter = TimeSpan.FromSeconds(Number(v, "exit-after"))),
        new("sign-out", null, null, false, false, (o, v) => o.SignOut = Flag(v)),
        new("version", "v", null, false, false, (o, v) => o.Version = Flag(v)),
        new("help", "h", null, false, false, (o, v) => o.Help = Flag(v)),
    ];

    /// <summary>Parses environment variables (ACCESSDECK_TENANT, ACCESSDECK_ROLE="A;B", …) and then the command line.</summary>
    public static Options Parse(IReadOnlyList<string> args, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var o = new Options();
        foreach (var def in Defs.Where(d => d.Env))
        {
            var name = EnvName(def.Name);
            if (env(name) is not { Length: > 0 } raw) continue;
            var values = def.Repeatable ? raw.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [raw.Trim()];
            try { foreach (var v in values) def.Apply(o, v); }
            catch (OptionsException ex) { throw new OptionsException($"{name}: {ex.Message}"); }
        }

        // Repeatable options given on the command line replace the environment's list.
        var replaced = new HashSet<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is "/?" or "-?") { o.Help = true; continue; }
            string key;
            string? inline = null;
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                key = arg[2..];
                var eq = key.IndexOf('=');
                if (eq >= 0) (key, inline) = (key[..eq], key[(eq + 1)..]);
            }
            else if (arg.StartsWith('-') && arg.Length == 2) key = arg[1..];
            else throw new OptionsException($"Unexpected argument '{arg}'. Use --help.");

            var def = Defs.FirstOrDefault(d => d.Name.Equals(key, StringComparison.OrdinalIgnoreCase) || (d.Short is { } s && s == key))
                ?? throw new OptionsException($"Unknown option '{arg}'. Use --help.");
            string value;
            if (def.Value is null) value = inline ?? "true";
            else if (inline is not null) value = inline;
            else if (i + 1 < args.Count) value = args[++i];
            else throw new OptionsException($"Missing value for --{def.Name} <{def.Value}>.");

            if (def.Repeatable && replaced.Add(def.Name))
            {
                if (def.Name == "role") o.EntraRoles.Clear();
                else if (def.Name == "azure-role") o.AzureRoles.Clear();
                else if (def.Name == "tap-user") o.TapUsers.Clear();
            }
            try { def.Apply(o, value); }
            catch (OptionsException ex) { throw new OptionsException($"--{def.Name}: {ex.Message}"); }
        }
        return o;
    }

    public static string EnvName(string option) => EnvPrefix + option.Replace('-', '_').ToUpperInvariant();

    public static string AppVersion =>
        typeof(Options).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static string HelpText => $"""
        AccessDeck {AppVersion} — terminal cockpit for Microsoft Entra PIM role activation and Temporary Access Passes.

        Usage: accessdeck [options]

        Tenant and sign-in
          -c, --config <path>        Config file. Default: accessdeck.json (or pim-config.json) in the current directory,
                                     next to the executable or a parent of either, then the AccessDeck home folder.
              --no-config            Ignore config files; use only options and environment variables.
          -t, --tenant <id|domain>   Tenant to sign in to (overrides tenantId).
          -u, --account <upn>        Expected account; sign-in is refused for another account (overrides userPrincipalName).
              --auth <mode>          broker (Windows account manager, default), browser or devicecode.
              --no-azure             Skip Azure Resource Manager (directory roles and TAPs only).

        PIM activation defaults
          -j, --justification <text> Justification sent with activations.
          -d, --duration <hours>     Requested duration (clamped to each role's policy maximum).
              --ticket <number>      Ticket number.   --ticket-system <name>   Ticket system.
          -r, --role <name>          Favorite directory role (repeatable; added to the config's entraRoles).
          -a, --azure-role <role@scope>
                                     Favorite Azure role (repeatable). scope is a subscription name or id, or a full
                                     resource scope, e.g. "Owner@My Subscription" or "Reader@/subscriptions/…/resourceGroups/rg".

        Temporary Access Pass
              --tap-lifetime <hours> Default TAP lifetime.    --tap-once / --tap-reusable   Default TAP usage.
              --tap-user <upn>       Track a user on the TAP tab (repeatable).

        Other
              --tab pim|tap|consent  Tab shown at start.
              --no-update-check      Don't check GitHub for a newer release (overrides updateCheck).
              --home <dir>           Folder for local state, sign-in records and the user config (default %LOCALAPPDATA%\AccessDeck).
              --demo                 Simulated tenant; explore the UI without signing in.
              --sign-out             Forget saved sign-in records and exit.
          -v, --version              Print the version.     -h, --help   Show this help.
              --driver <name>, --exit-after <seconds>   Diagnostics.

        Environment variables: every option except --home, --exit-after, --sign-out, --tap-reusable, --version and --help can
        also be set as ACCESSDECK_<OPTION> (e.g. ACCESSDECK_TENANT, ACCESSDECK_NO_AZURE=1, ACCESSDECK_ROLE="Global Reader;User Administrator").
        ACCESSDECK_HOME sets the home folder. Precedence: command line > environment > config file > defaults.
        """;

    private static bool Flag(string v) => v.Trim().ToLowerInvariant() switch
    {
        "" or "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => throw new OptionsException($"'{v}' is not a boolean (true/false)."),
    };

    private static double Number(string v, string name)
        => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 0
            ? d
            : throw new OptionsException($"'{v}' is not a valid number for {name}.");

    private static double Hours(string v, string name)
        => Number(v, name) is var h && h > 0 ? h : throw new OptionsException($"{name} must be greater than 0.");

    private static AuthMode ParseAuth(string v)
        => Enum.TryParse<AuthMode>(v, ignoreCase: true, out var m) && Enum.IsDefined(m)
            ? m
            : throw new OptionsException($"Unknown auth mode '{v}' (broker, browser, devicecode).");

    private static StartTab ParseTab(string v)
        => Enum.TryParse<StartTab>(v, ignoreCase: true, out var t) && Enum.IsDefined(t) ? t : throw new OptionsException($"Unknown tab '{v}' (pim, tap, consent).");

    internal static FavoriteRole ParseAzureRole(string v)
    {
        var at = v.LastIndexOf('@');
        if (at <= 0 || at == v.Length - 1) throw new OptionsException($"'{v}' must be <role>@<subscription name|id|scope>.");
        var (role, scope) = (v[..at].Trim(), v[(at + 1)..].Trim());
        return scope.StartsWith('/') ? new FavoriteRole(role, Scope: scope.TrimEnd('/')) : new FavoriteRole(role, Subscription: scope);
    }
}
