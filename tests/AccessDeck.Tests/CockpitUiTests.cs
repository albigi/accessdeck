using System.Text;
using AccessDeck.Config;
using AccessDeck.Consent;
using AccessDeck.Demo;
using AccessDeck.Ui;
using AccessDeck.Update;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;

namespace AccessDeck.Tests;

/// <summary>Drives the cockpit headlessly against the demo backends and checks the rendered screens.</summary>
public sealed class CockpitUiTests
{
    [Fact]
    public void DemoCockpit_ActivatesFavoritesAndIssuesTap()
    {
        Environment.SetEnvironmentVariable("ACCESSDECK_HOME", Directory.CreateTempSubdirectory("accessdeck-ui").FullName);
        var tap = new DemoTapBackend { Latency = TimeSpan.FromMilliseconds(20) };
        var state = new AppState();
        state.TrackedTapUsers.AddRange(tap.SeedUsers);
        var ctx = new CockpitContext
        {
            // Policies load slowly so the activation below is confirmed while the background refresh is still running
            // (that used to refuse the action with "Busy").
            Pim = new DemoPimBackend { Latency = TimeSpan.FromMilliseconds(20), PolicyLatency = TimeSpan.FromMilliseconds(1500) },
            Tap = tap,
            Consent = new DemoConsentBackend { Latency = TimeSpan.FromMilliseconds(20) },
            Config = new AppConfig { TenantId = "demo" },
            State = state,
            StateKey = "demo",
            Identity = "demo.admin@contoso.com",
            Connections = "Graph ● ARM ●",
            Demo = true,
        };

        using var app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(160, 45);
        using var window = new CockpitWindow(app, ctx);
        var injector = app.GetInputInjector();
        var screens = new List<(string Step, string Screen)>();
        Exception? failure = null;

        // Each step: (label, keys to send after capturing the screen).
        // ↑ on the first row must not leave the table (tab headers never take focus); Ctrl+End jumps to the last row;
        // ↓ past it focuses the first button of the frame's button bar.
        var steps = new (string Label, Key[] Keys)[]
        {
            ("loaded", [Key.CursorUp, Key.CursorUp, Key.CursorUp, Key.F4]),
            ("favorites-checked", [Key.End.WithCtrl, Key.CursorDown, Key.CursorRight, Key.CursorRight, Key.CursorLeft, Key.CursorLeft, Key.Enter]),
            ("activate-dialog", [Key.Enter]),
            ("activation-results", [Key.Enter]),
            // Switches to the TAP tab with a mouse click on its name (see clicks below).
            ("after-activation", []),
            ("tap-tab", [Key.F9]),
            ("save-dialog", [Key.Esc]),
            // Three tabs: Shift+Tab from TAP goes back to PIM, Tab goes forward again.
            ("tap-tab-again", [Key.Tab.WithShift]),
            ("pim-via-tab", [Key.Tab]),
            ("tap-via-tab", [Key.Space, Key.Space]),
            ("tap-checked", [Key.End.WithCtrl, Key.CursorDown, Key.Enter]),
            ("issue-dialog", [Key.Enter]),
            ("replace-confirm-or-results", []),
        };
        // Screen position of the "Temporary Access Pass" tab name (row 2, after " PIM roles ").
        var clicks = new Dictionary<string, System.Drawing.Point> { ["after-activation"] = new(20, 2) };
        // Steps that must not be captured until background loading has rendered this text (slow CI runners).
        var waitFor = new Dictionary<string, string>
        {
            ["loaded"] = "Authentication Administrator",
            ["after-activation"] = "● ACTIVE",
            ["tap-tab"] = "Adele Vance",
        };
        var i = 0;
        var waits = 0;
        // Fast watcher so the short-lived progress dialog is captured however quickly the action completes.
        app.TimedEvents!.Add(TimeSpan.FromMilliseconds(25), () =>
        {
            if (screens.Any(s => s.Step == "working")) return false;
            if (app.TopRunnable is Terminal.Gui.ViewBase.View { Title: Dialogs.WaitTitle })
            {
                app.LayoutAndDraw(true);
                screens.Add(("working", app.Driver.ToString()!));
                return false;
            }
            return i <= steps.Length;
        });
        app.TimedEvents.Add(TimeSpan.FromMilliseconds(400), () =>
        {
            try
            {
                app.LayoutAndDraw(true);
                // While an action runs behind the modal progress dialog, record it once and wait for it to close.
                if (app.TopRunnable is Terminal.Gui.ViewBase.View { Title: Dialogs.WaitTitle })
                {
                    if (!screens.Any(s => s.Step == "working")) screens.Add(("working", app.Driver.ToString()!));
                    return true;
                }
                if (i >= steps.Length)
                {
                    app.RequestStop(app.TopRunnable);
                    return i++ < steps.Length + 6;
                }
                var screen = app.Driver.ToString()!;
                if (waitFor.TryGetValue(steps[i].Label, out var needle) && !screen.Contains(needle) && waits++ < 50)
                    return true;
                waits = 0;
                var (label, keys) = steps[i++];
                screens.Add((label, screen));
                // Inject from a one-shot timer: a key that opens a modal dialog starts a nested
                // run loop, which must not block this stepping callback.
                if (keys.Length > 0)
                    app.TimedEvents.Add(TimeSpan.Zero, () =>
                    {
                        foreach (var k in keys) injector.InjectKey(k, new InputInjectionOptions { Mode = InputInjectionMode.Direct });
                        return false;
                    });
                if (clicks.TryGetValue(label, out var at))
                    app.TimedEvents.Add(TimeSpan.Zero, () =>
                    {
                        injector.InjectMouse(new Mouse { Flags = MouseFlags.LeftButtonClicked, ScreenPosition = at },
                            new InputInjectionOptions { Mode = InputInjectionMode.Direct });
                        return false;
                    });
                return true;
            }
            catch (Exception ex)
            {
                failure = ex;
                app.RequestStop(app.TopRunnable);
                return false;
            }
        });
        using var watchdog = new Timer(_ => app.Invoke(() =>
        {
            failure ??= new TimeoutException($"UI test stalled at step {i}.");
            while (app.TopRunnable is { } top) { app.RequestStop(top); if (top == window) break; }
        }), null, TimeSpan.FromSeconds(120), System.Threading.Timeout.InfiniteTimeSpan);
        app.Run(window);

        var dump = new StringBuilder();
        foreach (var (step, screen) in screens) dump.AppendLine($"===== {step}").AppendLine(screen);
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "accessdeck-ui.txt"), dump.ToString());

        Assert.Null(failure);
        var byStep = screens.ToDictionary(s => s.Step, s => s.Screen);
        Assert.Contains("Authentication Administrator", byStep["loaded"]);
        Assert.Contains("Active roles", byStep["loaded"]);
        Assert.Contains("★ Favorites", byStep["loaded"]);
        Assert.Contains("PIM roles", byStep["loaded"]);
        Assert.Contains("Temporary Access Pass", byStep["loaded"]);
        Assert.Contains("Directory", byStep["loaded"]);
        Assert.Contains("Azure", byStep["loaded"]);
        Assert.Contains("○ not active", byStep["loaded"]);
        Assert.Contains("[x]", byStep["favorites-checked"]);
        Assert.Contains("Justification", byStep["activate-dialog"]);
        Assert.Contains(Dialogs.WaitTitle, byStep["working"]);
        Assert.Contains("Activating", byStep["working"]);
        Assert.Contains("Activation results", byStep["activation-results"]);
        Assert.DoesNotContain("Busy", byStep["activation-results"]);
        Assert.Contains("● ACTIVE", byStep["after-activation"]);
        Assert.Contains("succeeded", byStep["after-activation"]);
        Assert.Contains("Adele Vance", byStep["tap-tab"]);
        Assert.Contains("▸ Temporary Access Pass", byStep["tap-tab"]);
        Assert.Contains("▸ PIM roles", byStep["pim-via-tab"]);
        Assert.Contains("Eligible roles", byStep["pim-via-tab"]);
        Assert.Contains("▸ Temporary Access Pass", byStep["tap-via-tab"]);
        Assert.Contains("Save to config", byStep["tap-tab"]);
        Assert.Contains("F9", byStep["tap-tab"]);
        Assert.Contains("tap.users", byStep["save-dialog"]);
        Assert.Contains("accessdeck.demo.json", byStep["save-dialog"]);
        Assert.Contains("Lifetime", byStep["issue-dialog"]);
    }

    [Fact]
    public void Cockpit_OffersUpdateInStatusBarAndConfirmsBeforeInstalling()
    {
        Environment.SetEnvironmentVariable("ACCESSDECK_HOME", Directory.CreateTempSubdirectory("accessdeck-ui").FullName);
        var updater = new FakeUpdater();
        var ctx = new CockpitContext
        {
            Pim = new DemoPimBackend { Latency = TimeSpan.FromMilliseconds(20) },
            Tap = new DemoTapBackend { Latency = TimeSpan.FromMilliseconds(20) },
            Consent = new DemoConsentBackend { Latency = TimeSpan.FromMilliseconds(20) },
            Config = new AppConfig { TenantId = "demo" },
            State = new AppState(),
            StateKey = "demo",
            Identity = "demo.admin@contoso.com",
            Connections = "Graph ● ARM ●",
            Demo = true,
            Updater = updater,
            UpdatedFrom = "0.0.9",
            UpdateCheckDelay = TimeSpan.Zero,
        };

        using var app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(160, 45);
        using var window = new CockpitWindow(app, ctx);
        var screens = Drive(app, window,
        [
            ("offered", "Update to v9.9.9", [Key.U.WithCtrl]),
            ("confirm", "Update and restart", [Key.Esc]),
            ("declined", null, [Key.Tab]),
            ("tap-tab", "▸ Temporary Access Pass", [Key.F1]),
            ("help", "update and restart", [Key.U.WithCtrl]),
            ("help-after-ctrl-u", null, [Key.Esc]),
        ]);

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "accessdeck-ui-update.txt"), string.Join("\n\n", screens.Select(s => $"== {s.Key}\n{s.Value}")));
        var log = string.Join("\n", window.ActivityLog);
        Assert.Contains("Updated AccessDeck from v0.0.9 to v0.1.0", log);
        Assert.Contains("AccessDeck v9.9.9 is available (you have v0.1.0)", log);
        Assert.Contains("Removed previous version(s) left by an update: accessdeck.exe.0.0.9.old", log);
        Assert.Contains("Update AccessDeck from v0.1.0 to v9.9.9", screens["confirm"]);
        Assert.DoesNotContain("Update and restart", screens["declined"]);
        Assert.Contains("Update to v9.9.9", screens["tap-tab"]);
        Assert.DoesNotContain("Update and restart", screens["help-after-ctrl-u"]);
        Assert.Equal(0, updater.Prepared);
        Assert.Null(window.Restart);
    }

    [Fact]
    public void DemoCockpit_GrantsAndRevokesAppConsent()
    {
        Environment.SetEnvironmentVariable("ACCESSDECK_HOME", Directory.CreateTempSubdirectory("accessdeck-ui").FullName);
        var consent = new DemoConsentBackend { Latency = TimeSpan.FromMilliseconds(20) };
        var state = new AppState();
        state.TrackedApps.AddRange(consent.SeedApps);
        var ctx = new CockpitContext
        {
            Pim = new DemoPimBackend { Latency = TimeSpan.FromMilliseconds(20) },
            Tap = new DemoTapBackend { Latency = TimeSpan.FromMilliseconds(20) },
            Consent = consent,
            Config = new AppConfig { TenantId = "demo", StartTab = StartTab.Consent },
            State = state,
            StateKey = "demo",
            Identity = "demo.admin@contoso.com",
            Connections = "Graph ● ARM ●",
            Demo = true,
        };
        static Key[] Type(string text) => text.Select(c => (Key)c).ToArray();

        using var app = Application.Create();
        app.Init("ansi");
        app.Driver!.SetScreenSize(160, 45);
        using var window = new CockpitWindow(app, ctx);
        // Apps: HR Sync (2 grants), Portal (none), Graph Command Line Tools (4 delegated grants: offline_access, openid, profile, User.Read).
        var screens = Drive(app, window,
        [
            // Select the last app, then move the cursor away: the selection (and F2's target) stays.
            ("loaded", "6 admin-consented", [Key.End.WithCtrl, Key.Space, Key.Home.WithCtrl]),
            ("selected", "Command Line Tools (4)", [Key.F2]),
            ("grant-dialog", "Policy.Read.All", [.. Type("policy"), Key.Enter]),
            ("filtered", "1 delegated permission(s)", [Key.Space]),
            ("marked", null, [Key.G.WithAlt]),
            ("grant-confirm", "permissions to Microsoft Graph Command Line Tools", [Key.G.WithAlt]),
            // ↓ from the first app passes the other apps and the button bar into the grants; Policy.Read.All sorts between openid and profile: row 2.
            ("granted", "Command Line Tools (5)", [Key.CursorDown, Key.CursorDown, Key.CursorDown, Key.CursorDown, Key.CursorDown, Key.CursorDown, Key.Space, Key.F3]),
            ("revoke-confirm", "Revoke 1 permission(s)", [Key.R.WithAlt]),
            ("revoked", "6 admin-consented", [Key.F4]),
            ("add-dialog", "Add apps to track", [.. Type("reporting"), Key.Enter]),
            ("add-results", "1 result(s)", [Key.D.WithAlt]),
            ("added", "Tracked apps (4)", []),
        ]);

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "accessdeck-ui-consent.txt"), string.Join("\n\n", screens.Select(s => $"== {s.Key}\n{s.Value}")));
        var log = string.Join("\n", window.ActivityLog);
        Assert.Contains("▸ App consent", screens["loaded"]);
        Assert.Contains("no admin consent", screens["loaded"]);
        Assert.Contains("Admin consent · Contoso HR Sync (2)", screens["loaded"]);
        Assert.Contains("User.Read.All", screens["loaded"]);
        Assert.DoesNotContain("User.Read.All", screens["selected"]);
        Assert.Contains("(•) Microsoft Graph Command Line Tools", screens["selected"]);
        Assert.Contains("4 delegated", screens["selected"]);
        Assert.Contains("Grant to: Microsoft Graph Command Line Tools", screens["grant-dialog"]);
        Assert.Contains("Delegated: Policy.Read.All", screens["grant-confirm"]);
        Assert.Contains("✔ Microsoft Graph Command Line Tools · Microsoft Graph · Policy.Read.All: Granted", log);
        Assert.Contains("✔ Grant consent: 1 of 1 succeeded.", log);
        Assert.Contains("Revoke 1 permission(s) of Microsoft Graph Command Line Tools", screens["revoke-confirm"]);
        Assert.Contains("Policy.Read.All", screens["revoke-confirm"]);
        Assert.Contains("they lose these", screens["revoke-confirm"]);
        Assert.Contains("✔ Revoke consent: 1 of 1 succeeded.", log);
        Assert.Contains("Contoso Reporting", screens["added"]);
        Assert.Contains(state.TrackedApps, a => a.DisplayName == "Contoso Reporting");
    }

    /// <summary>
    /// Runs the cockpit, capturing a screen per step (after waiting for its text, if any) and then sending its keys; stops
    /// after the last step.
    /// </summary>
    private static Dictionary<string, string> Drive(IApplication app, CockpitWindow window, (string Label, string? WaitFor, Key[] Keys)[] steps)
    {
        var injector = app.GetInputInjector();
        var screens = new Dictionary<string, string>();
        Exception? failure = null;
        var i = 0;
        var waits = 0;
        app.TimedEvents!.Add(TimeSpan.FromMilliseconds(250), () =>
        {
            try
            {
                app.LayoutAndDraw(true);
                if (i >= steps.Length)
                {
                    app.RequestStop(app.TopRunnable);
                    return i++ < steps.Length + 6;
                }
                var screen = app.Driver!.ToString()!;
                if (steps[i].WaitFor is { } needle && !screen.Contains(needle) && waits++ < 80) return true;
                waits = 0;
                var (label, _, keys) = steps[i++];
                screens[label] = screen;
                // From a one-shot timer: a key that opens a modal dialog starts a nested run loop.
                app.TimedEvents.Add(TimeSpan.Zero, () =>
                {
                    foreach (var k in keys) injector.InjectKey(k, new InputInjectionOptions { Mode = InputInjectionMode.Direct });
                    return false;
                });
                return true;
            }
            catch (Exception ex)
            {
                failure = ex;
                app.RequestStop(app.TopRunnable);
                return false;
            }
        });
        using var watchdog = new Timer(_ => app.Invoke(() =>
        {
            failure ??= new TimeoutException($"UI test stalled at step {i}.");
            while (app.TopRunnable is { } top) { app.RequestStop(top); if (top == window) break; }
        }), null, TimeSpan.FromSeconds(120), System.Threading.Timeout.InfiniteTimeSpan);
        app.Run(window);
        Assert.Null(failure);
        return screens;
    }

    private sealed class FakeUpdater : IUpdater
    {
        public int Prepared { get; private set; }
        public string CurrentVersion => "0.1.0";

        public Task<UpdateCheckResult> CheckAsync(CancellationToken ct)
            => Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.Available, DateTimeOffset.UtcNow.AddHours(6), "v9.9.9", UpdateService.ReleasesPage));

        public Task<RestartRequest> PrepareAsync(string tag, CancellationToken ct)
        {
            Prepared++;
            return Task.FromException<RestartRequest>(new UpdateException("Not in tests."));
        }

        public IReadOnlyList<string> Cleanup() => ["accessdeck.exe.0.0.9.old"];
    }
}
