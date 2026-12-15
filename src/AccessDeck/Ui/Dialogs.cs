using System.Collections.ObjectModel;
using System.Globalization;
using AccessDeck.Config;
using AccessDeck.Consent;
using AccessDeck.Pim;
using AccessDeck.Tap;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace AccessDeck.Ui;

internal static class Dialogs
{
    private const int LabelWidth = 18;

    public static ActivationRequest? Activate(IApplication app, IReadOnlyList<EligibleRole> roles, RoleDefaults defaults)
    {
        var maxima = roles.Select(r => r.Policy?.MaxDuration).OfType<TimeSpan>().ToList();
        var needsTicket = roles.Any(r => r.Policy?.RequiresTicket == true);
        var approval = roles.Where(r => r.Policy?.RequiresApproval == true).Select(r => r.RoleName).ToList();

        var lines = roles.Take(8).Select(r => $"  • {r.RoleName} — {r.ScopeDisplay}").ToList();
        if (roles.Count > 8) lines.Add($"  … and {roles.Count - 8} more");
        if (maxima.Count > 0) lines.Add($"Policy maximum: {Format.Duration(maxima.Min())} (longer requests are clamped per role)");
        if (approval.Count > 0) lines.Add($"Approval required: {string.Join(", ", approval)}");

        var justification = defaults.Justification;
        var hours = Format.Hours(defaults.DurationHours);
        var ticket = defaults.TicketNumber ?? "";
        var system = defaults.TicketSystem ?? "";
        while (true)
        {
            using var d = new Dialog { Title = $"Activate {roles.Count} role(s)", Width = Dim.Percent(80), Height = lines.Count + 12 };
            var info = new Label { X = 1, Y = 0, Width = Dim.Fill(1), Height = lines.Count, Text = string.Join('\n', lines) };
            var y = lines.Count + 1;
            var fJust = Field(d, "Justification:", justification, ref y);
            var fHours = Field(d, "Duration (hours):", hours, ref y);
            var fTicket = Field(d, needsTicket ? "Ticket number *:" : "Ticket number:", ticket, ref y);
            var fSystem = Field(d, "Ticket system:", system, ref y);
            d.Add(info);
            d.AddButton(new Button { Title = "_Cancel" });
            d.AddButton(new Button { Title = "_Activate" });
            fJust.SetFocus();
            app.Run(d);
            if (d.Result != 1) return null;

            justification = fJust.Text.Trim();
            hours = fHours.Text.Trim();
            ticket = fTicket.Text.Trim();
            system = fSystem.Text.Trim();
            var h = ParseHours(hours) ?? double.NaN;
            string? error = null;
            if (double.IsNaN(h)) error = "Duration must be a number of hours.";
            else if (h is < 0.5 or > 24 * 30) error = "Duration must be between 0.5 and 720 hours.";
            else if (justification.Length == 0) error = "A justification is required.";
            else if (needsTicket && ticket.Length == 0) error = "At least one selected role requires ticket information.";
            if (error is null)
                return new ActivationRequest(justification, TimeSpan.FromHours(h), ticket.Length == 0 ? null : ticket, system.Length == 0 ? null : system);
            MessageBox.ErrorQuery(app, "Invalid input", error, "_OK");
        }
    }

    public static TapRequest? IssueTap(IApplication app, IReadOnlyList<TapUserRow> rows, TapDefaults defaults)
    {
        var lines = rows.Take(8).Select(r => $"  • {r.User.DisplayName} <{r.User.UserPrincipalName}>").ToList();
        if (rows.Count > 8) lines.Add($"  … and {rows.Count - 8} more");
        lines.Add("Any existing TAP of these users is deleted first (a user can only have one).");

        var start = "";
        var hours = Format.Hours(defaults.LifetimeHours);
        var once = defaults.UsableOnce;
        while (true)
        {
            using var d = new Dialog { Title = $"Issue TAP for {rows.Count} user(s)", Width = Dim.Percent(80), Height = lines.Count + 11 };
            var info = new Label { X = 1, Y = 0, Width = Dim.Fill(1), Height = lines.Count, Text = string.Join('\n', lines) };
            var y = lines.Count + 1;
            var fStart = Field(d, "Start (local):", start, ref y);
            d.Add(new Label { X = LabelWidth + 1, Y = y++, Text = "empty = now, '+2h' / '+30m', or 'yyyy-MM-dd HH:mm'" });
            var fHours = Field(d, "Lifetime (hours):", hours, ref y);
            var cOnce = new CheckBox { X = LabelWidth + 1, Y = y, Text = "_One-time use", Value = once ? CheckState.Checked : CheckState.UnChecked };
            d.Add(info, cOnce);
            d.AddButton(new Button { Title = "_Cancel" });
            d.AddButton(new Button { Title = "_Issue" });
            fHours.SetFocus();
            app.Run(d);
            if (d.Result != 1) return null;

            start = fStart.Text.Trim();
            hours = fHours.Text.Trim();
            once = cOnce.Value == CheckState.Checked;
            string? error = null;
            DateTimeOffset? startAt = null;
            if (start.Length > 0)
            {
                startAt = ParseStart(start, DateTimeOffset.Now);
                if (startAt is null) error = "Start must be empty, '+<n>h', '+<n>m' or a local date/time.";
            }
            if (error is null && ParseHours(hours) is null) error = "Lifetime must be a number of hours.";
            else if (error is null)
            {
                var minutes = (int)Math.Round(ParseHours(hours)!.Value * 60);
                if (minutes is < TapRequest.MinMinutes or > TapRequest.MaxMinutes) error = "Lifetime must be between 10 minutes (0.17h) and 30 days (720h).";
                else return new TapRequest(startAt, minutes, once);
            }
            MessageBox.ErrorQuery(app, "Invalid input", error!, "_OK");
        }
    }

    internal static double? ParseHours(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out v)
            ? v : null;

    internal static DateTimeOffset? ParseStart(string text, DateTimeOffset now)
    {
        text = text.Trim();
        if (text.StartsWith('+') && text.Length > 2 && double.TryParse(text[1..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n >= 0)
        {
            return char.ToLowerInvariant(text[^1]) switch
            {
                'h' => now.AddHours(n),
                'm' => now.AddMinutes(n),
                'd' => now.AddDays(n),
                _ => null,
            };
        }
        return DateTimeOffset.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var dt) ? dt : null;
    }

    /// <summary>Search the directory and pick one or more users to track.</summary>
    public static IReadOnlyList<TrackedUser> AddUsers(IApplication app, ITapBackend backend, Action<string> log)
        => Pick(app, "Add users to track", "Name / UPN prefix, full UPN or object id. Enter = search, Space = mark, Tab to list.", "user", null,
            (q, _, ct) => backend.SearchUsersAsync(q, ct), u => $"{u.DisplayName,-30} {u.UserPrincipalName}", log);

    /// <summary>Search enterprise apps (service principals) and pick one or more to track.</summary>
    public static IReadOnlyList<ServicePrincipal> AddApps(IApplication app, IConsentBackend backend, Action<string> log)
        => Pick(app, "Add apps to track", "Display name words, app id or object id. Enter = search, Space = mark, Tab to list.", "app",
            "Only apps registered in my _tenant", backend.SearchAsync, a => $"{a.DisplayName,-40} {a.AppId}", log);

    /// <summary>
    /// Search-and-mark dialog. With <paramref name="filterLabel"/>, a checkbox narrows the search and allows an empty query.
    /// </summary>
    private static IReadOnlyList<T> Pick<T>(IApplication app, string title, string hint, string noun, string? filterLabel,
        Func<string, bool, CancellationToken, Task<IReadOnlyList<T>>> search, Func<T, string> format, Action<string> log)
    {
        using var d = new Dialog { Title = title, Width = Dim.Percent(80), Height = Dim.Percent(70) };
        var y = 0;
        var query = Field(d, "Search:", "", ref y);
        CheckBox? filter = null;
        if (filterLabel is not null) d.Add(filter = new CheckBox { X = LabelWidth + 1, Y = y++, Text = filterLabel });
        var status = new Label { X = 1, Y = y, Width = Dim.Fill(1), Text = hint };
        var results = new ObservableCollection<string>();
        List<T> found = [];
        var list = new ListView { X = 1, Y = y + 2, Width = Dim.Fill(1), Height = Dim.Fill(1), ShowMarks = true, MarkMultiple = true };
        list.SetSource(results);
        d.Add(status, list);
        var seq = 0;

        void Search()
        {
            var q = query.Text.Trim();
            var narrow = filter?.Value == CheckState.Checked;
            if (q.Length == 0 && !narrow) return;
            var mine = ++seq;
            status.Text = q.Length == 0 ? "Searching…" : $"Searching '{q}'…";
            _ = Task.Run(async () =>
            {
                try
                {
                    var items = await search(q, narrow, CancellationToken.None);
                    app.Invoke(() =>
                    {
                        if (mine != seq) return;
                        found = items.ToList();
                        results.Clear();
                        foreach (var i in found) results.Add(format(i));
                        status.Text = found.Count > 0 ? $"{found.Count} result(s). Space = mark, then Add."
                            : q.Length == 0 ? $"No {noun}s found." : $"No {noun}s match '{q}'.";
                        if (found.Count > 0) { list.SelectedItem = 0; list.SetFocus(); }
                    });
                }
                catch (Exception ex)
                {
                    app.Invoke(() => { if (mine == seq) status.Text = $"Search failed: {ex.Message}"; });
                    log($"{char.ToUpperInvariant(noun[0])}{noun[1..]} search failed: {ex.Message}");
                }
            });
        }

        query.Accepting += (_, e) => { e.Handled = true; Search(); };
        if (filter is not null) filter.ValueChanged += (_, _) => Search();
        d.AddButton(new Button { Title = "_Cancel" });
        d.AddButton(new Button { Title = "A_dd" });
        query.SetFocus();
        app.Run(d);
        seq++; // late search results must not touch the closed dialog
        if (d.Result != 1 || found.Count == 0) return [];
        var marked = list.GetAllMarkedItems().Where(i => i >= 0 && i < found.Count).Select(i => found[i]).ToList();
        if (marked.Count == 0 && list.SelectedItem is int sel && sel >= 0 && sel < found.Count) marked.Add(found[sel]);
        return marked;
    }

    private const string GraphAppId = "00000003-0000-0000-c000-000000000000";

    /// <summary>
    /// Pick an API (Microsoft Graph by default) and the delegated scopes or application roles to grant to <paramref name="apps"/>.
    /// <paramref name="rows"/> are the current grants, shown next to each permission. Null when cancelled.
    /// </summary>
    public static (ApiCatalog Api, List<ApiPermission> Permissions)? GrantPermissions(IApplication app, IConsentBackend backend,
        IReadOnlyList<ServicePrincipal> apps, IReadOnlyList<ConsentRow> rows, Action<string> log)
    {
        var names = string.Join(", ", apps.Take(3).Select(a => a.DisplayName)) + (apps.Count > 3 ? $" and {apps.Count - 3} more" : "");
        using var d = new Dialog { Title = "Grant admin consent", Width = Dim.Percent(85), Height = Dim.Percent(80) };
        d.Add(new Label { X = 1, Y = 0, Width = Dim.Fill(1), Text = $"Grant to: {names}" });
        var y = 2;
        var fApi = Field(d, "API:", "Microsoft Graph", ref y);
        var cApp = new CheckBox { X = LabelWidth + 1, Y = y++, Text = "_Application permissions (app-only) instead of delegated" };
        var fFilter = Field(d, "Filter:", "", ref y);
        var status = new Label { X = 1, Y = y + 1, Width = Dim.Fill(1), Text = "Loading Microsoft Graph…" };
        var list = new ListView { X = 1, Y = y + 2, Width = Dim.Fill(1), Height = Dim.Fill(1), ShowMarks = true, MarkMultiple = true };
        d.Add(cApp, status, list);

        ApiCatalog? catalog = null;
        List<ApiPermission> shown = [];
        var chosen = new HashSet<ApiPermission>();
        var seq = 0;

        void SyncMarks()
        {
            for (var i = 0; i < shown.Count; i++)
                if (list.Source is { } s && s.IsMarked(i)) chosen.Add(shown[i]);
                else chosen.Remove(shown[i]);
        }

        string Granted(ApiPermission p)
        {
            var n = apps.Count(a => rows.Any(r => r.ClientId == a.Id && r.Api?.Id == catalog!.Api.Id && r.Kind == p.Kind &&
                string.Equals(r.Permission, p.Value, StringComparison.OrdinalIgnoreCase)));
            return n == 0 ? "" : n == apps.Count ? "✔ granted" : $"✔ {n} of {apps.Count}";
        }

        void Show()
        {
            if (catalog is null) return;
            SyncMarks();
            var kind = cApp.Value == CheckState.Checked ? PermissionKind.Application : PermissionKind.Delegated;
            var f = fFilter.Text.Trim();
            shown = catalog.Permissions
                .Where(p => p.Kind == kind && (f.Length == 0 || p.Value.Contains(f, StringComparison.OrdinalIgnoreCase) ||
                    p.Description.Contains(f, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(p => p.Value, StringComparer.OrdinalIgnoreCase).ToList();
            list.SetSource(new ObservableCollection<string>(shown.Select(p => $"{p.Value,-38} {Granted(p),-14} {p.Description}")));
            for (var i = 0; i < shown.Count; i++)
                if (chosen.Contains(shown[i])) list.Source?.SetMark(i, true);
            list.SelectedItem = shown.Count > 0 ? 0 : null;
            status.Text = $"{catalog.Api.DisplayName}: {shown.Count} {kind.ToString().ToLowerInvariant()} permission(s)" +
                (chosen.Count > 0 ? $", {chosen.Count} marked" : "") + ". Space = mark, then Grant.";
            list.SetNeedsDraw();
        }

        void Load(string query)
        {
            var mine = ++seq;
            status.Text = $"Loading '{query}'…";
            _ = Task.Run(async () =>
            {
                try
                {
                    var appId = query;
                    if (!Guid.TryParse(query, out _))
                    {
                        var hits = await backend.SearchAsync(query, false, CancellationToken.None);
                        var exact = hits.Where(h => string.Equals(h.DisplayName, query, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (exact.Count > 1)
                            throw new InvalidOperationException($"{exact.Count} enterprise apps are named '{query}'; enter the app ID ({string.Join(", ", exact.Select(e => e.AppId))}).");
                        appId = (exact.FirstOrDefault() ?? hits.FirstOrDefault()
                            ?? throw new InvalidOperationException($"No enterprise app matches '{query}'.")).AppId;
                    }
                    var cat = await backend.GetCatalogAsync(appId, CancellationToken.None);
                    app.Invoke(() =>
                    {
                        if (mine != seq) return;
                        catalog = cat;
                        shown = [];
                        chosen.Clear();
                        fApi.Text = cat.Api.DisplayName;
                        Show();
                    });
                }
                catch (Exception ex)
                {
                    app.Invoke(() => { if (mine == seq) status.Text = $"Could not load the API: {ex.Message}"; });
                    log($"API lookup failed: {ex.Message}");
                }
            });
        }

        fApi.Accepting += (_, e) => { e.Handled = true; if (fApi.Text.Trim() is { Length: > 0 } q) Load(q); };
        fFilter.TextChanged += (_, _) => Show();
        fFilter.Accepting += (_, e) => { e.Handled = true; list.SetFocus(); };
        cApp.ValueChanged += (_, _) => Show();
        d.AddButton(new Button { Title = "_Cancel" });
        d.AddButton(new Button { Title = "_Grant" });
        Load(GraphAppId);
        fFilter.SetFocus();
        app.Run(d);
        seq++; // late loads must not touch the closed dialog
        if (d.Result != 1 || catalog is null) return null;
        SyncMarks();
        if (chosen.Count == 0 && list.SelectedItem is int sel && sel >= 0 && sel < shown.Count) chosen.Add(shown[sel]);
        return chosen.Count == 0 ? null : (catalog, chosen.ToList());
    }

    public static void Results(IApplication app, string title, IEnumerable<ActionResult> results)
    {
        var text = string.Join("\n\n", results.Select(r => $"{(r.Success ? "✔" : "✖")} {r.Target}\n   {r.Status}{(string.IsNullOrEmpty(r.Detail) ? "" : $": {r.Detail}")}"));
        ShowText(app, title, text, null);
    }

    /// <summary>Shows issued TAP codes (never logged) with a copy-to-clipboard action.</summary>
    public static void TapResults(IApplication app, IReadOnlyList<TapIssueResult> results)
    {
        var ok = results.Where(r => r.Success && r.Code is not null).ToList();
        var text = string.Join("\n\n", results.Select(r =>
        {
            var head = $"{(r.Success ? "✔" : "✖")} {r.User.DisplayName} <{r.User.UserPrincipalName}>";
            if (!r.Success) return $"{head}\n   Failed: {r.Detail}";
            var window = r.Tap is { } t ? $"{Format.Local(t.Start ?? t.Created)} → {Format.Local(t.End)}{(t.UsableOnce ? ", one-time" : ", reusable")}" : "";
            return $"{head}\n   TAP: {r.Code}\n   {window}{(string.IsNullOrEmpty(r.Detail) ? "" : $"\n   {r.Detail}")}";
        }));
        var copy = ok.Count == 0 ? null : string.Join(Environment.NewLine, ok.Select(r => $"{r.User.UserPrincipalName}\t{r.Code}"));
        ShowText(app, "Temporary Access Passes", text, copy);
    }

    private static void ShowText(IApplication app, string title, string text, string? clipboard)
    {
        var lineCount = text.Split('\n').Length;
        using var d = new Dialog { Title = title, Width = Dim.Percent(85), Height = Math.Clamp(lineCount + 6, 10, Math.Max(10, app.Screen.Height - 4)) };
        // TextView is obsolete in favour of a separate editor package; it is fine for read-only, selectable text.
#pragma warning disable CS0618
        var view = new TextView { X = 1, Y = 0, Width = Dim.Fill(1), Height = Dim.Fill(1), ReadOnly = true, WordWrap = true, Text = text };
        #pragma warning restore CS0618
        d.Add(view);
        if (clipboard is not null)
        {
            var copy = new Button { Title = "C_opy codes" };
            copy.Accepting += (_, e) =>
            {
                e.Handled = true;
                var done = app.Clipboard?.TrySetClipboardData(clipboard) == true || Clip.TrySet(clipboard);
                copy.Title = done ? "Copied ✔" : "Copy failed";
            };
            d.AddButton(copy);
        }
        d.AddButton(new Button { Title = "_Close" });
        app.Run(d);
    }

    /// <summary>Asks where to save the tracked TAP users; returns the chosen config path or null.</summary>
    public static string? SaveTrackedUsers(IApplication app, int count, string defaultPath)
    {
        using var d = new Dialog { Title = "Save tracked users to config", Width = Dim.Percent(80), Height = 11 };
        var info = new Label
        {
            X = 1, Y = 0, Width = Dim.Fill(1), Height = 3,
            Text = $"Writes the {count} tracked user(s) to \"tap.users\" in the config file, replacing the previous list.\n" +
                   "Other settings are kept. Users listed there are tracked automatically on every start.",
        };
        var y = 4;
        var fPath = Field(d, "Config file:", defaultPath, ref y);
        d.Add(info);
        d.AddButton(new Button { Title = "_Cancel" });
        d.AddButton(new Button { Title = "_Save" });
        fPath.SetFocus();
        app.Run(d);
        return d.Result == 1 && fPath.Text.Trim().Trim('"') is { Length: > 0 } path ? path : null;
    }

    public static bool Confirm(IApplication app, string title, string message, string action)
        => MessageBox.Query(app, title, message, "_Cancel", action) == 1;

    public const string WaitTitle = "Please wait";

    /// <summary>
    /// Modal progress dialog shown until <paramref name="task"/> completes: the rest of the cockpit is blocked and keys are
    /// ignored, so an action cannot be started twice or appear to be lost. Results are shown by the caller afterwards.
    /// With <paramref name="cancel"/>, Esc cancels it (the dialog stays until the task has stopped).
    /// </summary>
    public static void Wait(IApplication app, string message, Task task, CancellationTokenSource? cancel = null)
    {
        var started = DateTime.Now;
        var cancelling = false;
        // Loop in case something stops the dialog early (e.g. an application-level quit request).
        while (!task.IsCompleted)
        {
            var width = Math.Clamp(Math.Max(message.Length, cancel is null ? 0 : 50) + 12, 50, 90);
            using var d = new Dialog { Title = WaitTitle, Width = width, Height = 7 };
            var spinner = new SpinnerView { X = 1, Y = 1, AutoSpin = true, Visible = true };
            var text = new Label { X = 4, Y = 1, Width = Dim.Fill(1), Text = message };
            var elapsed = new Label { X = 4, Y = 3, Width = Dim.Fill(1), Text = "Waiting for the service…" };
            d.Add(spinner, text, elapsed);
            d.KeyDown += (_, key) =>
            {
                if (cancel is not null && key == Key.Esc && !cancelling)
                {
                    cancelling = true;
                    try { cancel.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
                key.Handled = true;
            };
            var running = true;
            app.TimedEvents?.Add(TimeSpan.FromMilliseconds(100), () =>
            {
                if (!running) return false;
                if (task.IsCompleted) { app.RequestStop(d); return false; }
                var status = cancelling ? "cancelling…" : cancel is null ? "waiting for the service…" : "waiting for the service… · Esc cancels";
                elapsed.Text = $"{DateTime.Now - started:mm\\:ss} elapsed · {status}";
                return true;
            });
            app.Run(d);
            running = false;
        }
    }

    public static void Help(IApplication app, bool demo)
    {
        const string text = """
            Navigation
              Tab / Shift+Tab   next / previous tab (also F8, Ctrl+PgDn/PgUp, or click the tab name); tabs never take focus
              ↑ / ↓             move through the rows; past the first/last row, move between tables and button bars
              ← / →             move between the buttons of a button bar (Enter / Space presses the button)
              Space / Enter     check / uncheck row     Ctrl+A               check / uncheck all rows
              Ctrl+U            update and restart, when the status bar offers a newer release
              Ctrl+Q            quit

            PIM roles tab                       (buttons: Activate, Favorites, Clear, Refresh / Deactivate, Refresh)
              State   ● ACTIVE (time left or permanent)   ◐ activation requested / awaiting approval   ○ not active
              Type    Directory = Entra ID (directory) role (magenta)   Azure = Azure resource role (cyan)
              F2  activate checked eligible roles (or the current row)
              F3  deactivate checked active roles (or the current row; PIM activations only)
              F4  check favorite roles (roles listed in the config file, marked ★)
              F6  clear all checks          F5  refresh roles and policies

            Temporary Access Pass tab           (buttons: Issue TAP, Delete TAP, Add users, Discover, Untrack, Save to config)
              F2  issue a TAP for checked users (replaces their current TAP)
              F3  delete the TAP of checked users
              F4  add users to track (directory search: name, UPN or object id)
              F6  discover users with a registered TAP (needs AuditLog.Read.All)
              F7  stop tracking checked users            F5  refresh
              F9  save the tracked users to "tap.users" in the config file (tracked on every start)

            App consent tab                     (buttons: Grant, Revoke, Add apps, Untrack, Refresh)
              One row per tenant-wide (admin) consented permission of each tracked enterprise app.
              Type    Delegated = for signed-in users (cyan)   Application = app-only, no signed-in user (magenta)
              F2  grant permissions of an API (Microsoft Graph by default) to checked apps
              F3  revoke checked permissions
              F4  add apps to track (search by name, app id or object id; optionally only apps of your tenant)
              F6  clear all checks          F7  stop tracking checked apps          F5  refresh
              Needs Cloud Application Administrator or Application Administrator (Privileged Role Administrator for
              Microsoft Graph application permissions), and consent from Grant-AccessDeckConsent.ps1 -IncludeAppConsent.

            Issued TAP codes are only shown in the result dialog (with copy) and never logged.
            Actions (activate, deactivate, issue / delete TAP, discover, grant / revoke consent) run behind a "Please wait"
            dialog; the outcome is shown in a results dialog and summarised in the activity log. Background refreshes never
            block actions.
            Times are local. Remaining times refresh every 30s, data every 5 minutes.
            """;
        ShowText(app, demo ? "Help (demo mode)" : "Help", text, null);
    }

    private static TextField Field(Dialog d, string label, string value, ref int y)
    {
        var l = new Label { X = 1, Y = y, Width = LabelWidth, Text = label };
        var f = new TextField { X = LabelWidth + 1, Y = y, Width = Dim.Fill(2), Text = value };
        d.Add(l, f);
        y++;
        return f;
    }
}

/// <summary>Fallback clipboard writer when the driver has no clipboard support.</summary>
internal static class Clip
{
    public static bool TrySet(string text)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("clip.exe") { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return false;
            p.StandardInput.Write(text);
            p.StandardInput.Close();
            return p.WaitForExit(3000) && p.ExitCode == 0;
        }
        catch { return false; }
    }
}
