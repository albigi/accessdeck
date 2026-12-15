using System.Text;
using AccessDeck;
using AccessDeck.Auth;
using AccessDeck.Config;
using AccessDeck.Consent;
using AccessDeck.Demo;
using AccessDeck.Http;
using AccessDeck.Pim;
using AccessDeck.Tap;
using AccessDeck.Ui;
using AccessDeck.Update;
using Terminal.Gui.App;
using Terminal.Gui.Views;

Console.OutputEncoding = Encoding.UTF8;

// Set only by the previous version when it restarts into this one after an update.
var updatedFrom = Environment.GetEnvironmentVariable(UpdateService.UpdatedFromVariable);
Environment.SetEnvironmentVariable(UpdateService.UpdatedFromVariable, null);
if (!SemVersion.TryParse(updatedFrom, out _)) updatedFrom = null;

Options options;
AppConfig config;
try
{
    options = Options.Parse(args);
    if (options.Help) { Console.WriteLine(Options.HelpText); return 0; }
    if (options.Version) { Console.WriteLine($"accessdeck {Options.AppVersion}"); return 0; }
    if (options.Home is { } home) Environment.SetEnvironmentVariable(AppState.HomeVariable, Path.GetFullPath(home));
    if (options.SignOut)
    {
        TokenProvider.SignOut();
        Console.WriteLine($"Removed saved sign-in records from {AppState.Directory}. The next start prompts for an account.");
        return 0;
    }
    config = AppConfig.Resolve(options);
}
catch (Exception ex) when (ex is OptionsException or InvalidDataException or System.Text.Json.JsonException or IOException)
{
    return Fail(ex.Message);
}

var demo = options.Demo;
if (demo && config.TenantId.Length == 0) config.TenantId = "demo";
if (config.TenantId.Length == 0)
    return Fail($"""
        No tenant configured. Use --tenant <id|domain>, set {Options.EnvName("tenant")}, or create {AppConfig.FileName}
        (see accessdeck.example.json) in the current directory or {AppState.Directory}. Try --demo to explore the UI.
        """);
CockpitContext ctx;
TokenProvider? tokens = null;
RestClient? rest = null;
if (demo)
{
    var tapDemo = new DemoTapBackend();
    var consentDemo = new DemoConsentBackend();
    var state = AppState.Load("demo");
    if (state.TrackedTapUsers.Count == 0) state.TrackedTapUsers.AddRange(tapDemo.SeedUsers);
    if (state.TrackedApps.Count == 0) state.TrackedApps.AddRange(consentDemo.SeedApps);
    state.Track(config.TapUsers);
    ctx = new CockpitContext
    {
        Pim = new DemoPimBackend(), Tap = tapDemo, Consent = consentDemo, Config = config, State = state, StateKey = "demo",
        Identity = "demo.admin@contoso.com (Demo Admin)", Connections = "Graph ● ARM ● (simulated)", Demo = true,
        UpdatedFrom = updatedFrom,
    };
}
else
{
    Console.WriteLine($"AccessDeck {Options.AppVersion} — tenant {config.TenantId}" + (config.SourcePath is { } src ? $" ({src})" : ""));
    tokens = new TokenProvider(config.TenantId, config.Auth, config.UserPrincipalName);
    rest = new RestClient(tokens);

    Console.WriteLine("Signing in to Microsoft Graph…");
    var me = await rest.GetAsync(Api.Graph, "/v1.0/me?$select=id,displayName,userPrincipalName,mail,otherMails");
    if (!me.Ok) return Fail($"Graph sign-in failed: {me.ErrorText}\nTry --auth browser or --auth devicecode, or --sign-out to pick another account.");
    var meId = me.Body.Str("id")!;
    var meUpn = me.Body.Str("userPrincipalName") ?? "";
    var meName = me.Body.Str("displayName") ?? meUpn;
    var identities = new[] { meUpn, me.Body.Str("mail") }.Concat(me.Body.Strings("otherMails")).ToList();
    if (config.UserPrincipalName is { } expected && !Identity.Matches(expected, identities))
        return Fail($"Signed in as '{meUpn}', but the expected account is '{expected}' (--account / userPrincipalName). Run with --sign-out and sign in with the right account.");
    Console.WriteLine($"  ✔ {meName} ({meUpn})");

    var azure = false;
    if (config.Azure)
    {
        Console.WriteLine("Connecting to Azure Resource Manager…");
        azure = await ProbeArmAsync(tokens, meId);
        if (!azure) Console.WriteLine("  ⚠ Azure roles disabled for this session; Entra roles and TAPs remain available.");
    }

    var stateKey = config.TenantId;
    var state = AppState.Load(stateKey);
    state.Track(config.TapUsers);
    ctx = new CockpitContext
    {
        Pim = new PimService(rest, config, meId, azure),
        Tap = new TapService(rest),
        Consent = new ConsentService(rest),
        Config = config,
        State = state,
        StateKey = stateKey,
        Identity = $"{meName} ({config.UserPrincipalName ?? meUpn})",
        Connections = $"Graph ●  ARM {(azure ? $"● ({tokens.ArmSource})" : config.Azure ? "○ off" : "○ disabled")}",
        Updater = UpdateService.ForThisProcess(),
        UpdatedFrom = updatedFrom,
    };
}

RestartRequest? restart = null;
using (IApplication app = Application.Create())
{
    app.Init(options.Driver);
    using var window = new CockpitWindow(app, ctx);
    if (tokens is not null)
    {
        tokens.DeviceCodeSink = message =>
        {
            window.Log("Sign-in required — see dialog.");
            app.Invoke(() => MessageBox.Query(app, "Sign-in required", message, "_OK"));
        };
    }
    Action<Api> claimsChallenge = api => window.Log($"{api}: additional authentication (MFA / authentication context) required — complete the sign-in prompt.");
    if (rest is not null) rest.ClaimsChallenge += claimsChallenge;
    if (options.ExitAfter is { } after) app.TimedEvents?.Add(after, () => { app.RequestStop(); return false; });
    app.Run(window);
    restart = window.Restart;
    // Nothing may write to the console (or the closed window) while the updated version runs in it.
    if (tokens is not null) tokens.DeviceCodeSink = _ => { };
    if (rest is not null) rest.ClaimsChallenge -= claimsChallenge;
}
if (restart is not null) return UpdateService.Relaunch(restart, args);
Console.WriteLine("AccessDeck closed.");
return 0;

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

static async Task<bool> ProbeArmAsync(TokenProvider tokens, string expectedOid)
{
    for (var attempt = 0; attempt < 2; attempt++)
    {
        try
        {
            var token = await tokens.GetTokenAsync(Api.Arm, null, null, CancellationToken.None);
            var claims = TokenProvider.ReadClaims(token);
            if (claims.TryGetValue("oid", out var oid) && !oid.Equals(expectedOid, StringComparison.OrdinalIgnoreCase))
            {
                var who = claims.GetValueOrDefault("upn") ?? claims.GetValueOrDefault("unique_name") ?? oid;
                if (tokens.ArmSource == "Azure CLI" && attempt == 0)
                {
                    Console.WriteLine($"  Azure CLI is signed in as '{who}'; switching to interactive sign-in.");
                    tokens.UseInteractiveArm();
                    continue;
                }
                Console.WriteLine($"  ✖ ARM token belongs to '{who}', not the Graph user.");
                return false;
            }
            Console.WriteLine($"  ✔ via {tokens.ArmSource}");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ✖ {ex.GetBaseException().Message.Split('\n')[0]}");
            return false;
        }
    }
    return false;
}
