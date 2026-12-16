using System.Collections.ObjectModel;
using AccessDeck.Auth;
using AccessDeck.Config;
using AccessDeck.Consent;
using AccessDeck.Pim;
using AccessDeck.Tap;
using AccessDeck.Update;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace AccessDeck.Ui;

public sealed class CockpitContext
{
    public required IPimBackend Pim { get; init; }
    public required ITapBackend Tap { get; init; }
    public required IConsentBackend Consent { get; init; }
    public required AppConfig Config { get; init; }
    public required AppState State { get; init; }
    public required string StateKey { get; init; }
    public required string Identity { get; init; }
    public required string Connections { get; init; }
    public bool Demo { get; init; }
    /// <summary>Self-update; null when this build can't update itself (dotnet run, demo, tests).</summary>
    public IUpdater? Updater { get; init; }
    /// <summary>The version this process was updated from (set after an update restart).</summary>
    public string? UpdatedFrom { get; init; }
    /// <summary>Delay before the first update check, so it doesn't compete with sign-in and the first refresh.</summary>
    public TimeSpan UpdateCheckDelay { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Main cockpit: PIM roles tab (eligible + active tables), TAP tab, App consent tab, activity log and F-key actions.</summary>
public sealed class CockpitWindow : Window
{
    private const int LogHeight = 7;
    private static readonly TimeSpan AutoRefresh = TimeSpan.FromMinutes(5);

    private readonly IApplication _app;
    private readonly CockpitContext _ctx;
    private readonly Label _header;
    private readonly Label _status;
    private readonly SpinnerView _spinner;
    /// <summary>Tab strip of non-focusable labels: tabs switch with Tab / F8 / a mouse click, never through focus navigation.</summary>
    private readonly Label _pimTabLabel, _tapTabLabel, _consentTabLabel;
    private readonly View _pimTab;
    private readonly View _tapTab;
    private readonly View _consentTab;
    private StartTab _tab;
    private readonly FrameView _eligibleFrame;
    private readonly FrameView _activeFrame;
    private readonly FrameView _tapFrame;
    private readonly FrameView _appsFrame, _grantsFrame;
    private readonly TableView _eligibleTable;
    private readonly TableView _activeTable;
    private readonly TableView _tapTable;
    /// <summary>App consent: tracked apps (the row cursor is the selected app) above the selected app's grants.</summary>
    private readonly TableView _appsTable, _grantsTable;
    private readonly ListView _logView;
    private readonly ObservableCollection<string> _log = [];
    private readonly Shortcut _f2, _f3, _f4, _f6, _f7, _f9;
    /// <summary>Ctrl+U "Update to vX": hidden until a newer release is found.</summary>
    private readonly Shortcut _update;
    private readonly StatusBar _statusBar;
    /// <summary>Arrow-key focus chain per tab: a table, then its button bar, and so on (the activity log follows the last stop).</summary>
    private readonly View[][] _pimStops, _tapStops, _consentStops;

    private List<EligibleRole> _eligible = [];
    private List<ActiveRole> _active = [];
    private List<TapUserRow> _tapRows = [];
    private List<ConsentRow> _consentRows = [];
    private List<ConsentApp> _consentApps = [];
    /// <summary>App ID of the app whose grants are shown (picked with Space/Enter, independent of the row cursor).</summary>
    private string? _selectedAppId;
    private List<ConsentRow> _grantRows = [];
    private DateTimeOffset? _pimRefreshed, _tapRefreshed, _consentRefreshed;
    /// <summary>App consent loads on first visit to its tab, so users who never open it are never asked for its scopes.</summary>
    private bool _consentLoaded;
    /// <summary>Background refreshes in flight (spinner only; they never block actions).</summary>
    private int _refreshing;
    /// <summary>A user action (activate, issue TAP, …) is running behind the modal progress dialog.</summary>
    private bool _acting;
    private volatile bool _closed;
    /// <summary>Activation requests accepted by PIM but not yet visible as active assignments, by role key.</summary>
    private readonly Dictionary<string, (string Status, DateTimeOffset At)> _requested = [];
    /// <summary>Cancelled when the window closes; stops background work and update checks.</summary>
    private readonly CancellationTokenSource _lifetime = new();
    private string? _offeredTag, _offeredNotes;
    private bool _checkingUpdate, _updateFailureLogged;
    private DateTimeOffset _nextUpdateCheck = DateTimeOffset.MaxValue;

    /// <summary>Set when the user installed an update; Program restarts into it after the window closes.</summary>
    public RestartRequest? Restart { get; private set; }

    /// <summary>The Activity log, oldest first (the pane shows only its tail).</summary>
    internal IReadOnlyList<string> ActivityLog => _log;

    public CockpitWindow(IApplication app, CockpitContext ctx)
    {
        _app = app;
        _ctx = ctx;
        Title = ctx.Demo ? "AccessDeck — DEMO" : "AccessDeck";
        Width = Dim.Fill();
        Height = Dim.Fill();

        _header = new Label { X = 0, Y = 0, Width = Dim.Fill(22), Height = 1 };
        _spinner = new SpinnerView { X = Pos.AnchorEnd(22), Y = 0, Visible = false, AutoSpin = true };
        _status = new Label { X = Pos.AnchorEnd(20), Y = 0, Width = 20, Height = 1, Text = "" };

        _eligibleTable = CreateTable();
        _activeTable = CreateTable();
        _tapTable = CreateTable();
        _appsTable = CreateTable();
        _grantsTable = CreateTable();

        // Each frame: a table above a one-line button bar.
        _eligibleTable.Height = Dim.Fill(1);
        _activeTable.Height = Dim.Fill(1);
        _tapTable.Height = Dim.Fill(1);
        _appsTable.Height = Dim.Fill(1);
        _grantsTable.Height = Dim.Fill(1);
        Button[] eligibleBar = [Btn("Activate", ActivatePim), Btn("★ Favorites", CheckFavorites), Btn("Clear checks", ClearPimChecks), Btn("Refresh", () => RefreshPim())];
        Button[] activeBar = [Btn("Deactivate", DeactivatePim), Btn("Refresh", () => RefreshPim())];
        Button[] tapBar =
        [
            Btn("Issue TAP", IssueTap), Btn("Delete TAP", DeleteTap), Btn("Add users…", AddUsers), Btn("Discover", DiscoverUsers),
            Btn("Untrack", RemoveUsers), Btn("Save to config…", SaveUsersToConfig), Btn("Refresh", () => RefreshTap()),
        ];
        Button[] appsBar = [Btn("Grant…", GrantConsent), Btn("Add apps…", AddApps), Btn("Untrack", UntrackApp), Btn("Refresh", () => RefreshConsent())];
        Button[] grantsBar = [Btn("Revoke", RevokeConsent), Btn("Clear checks", ClearConsentChecks)];

        _eligibleFrame = new FrameView { Title = "Eligible roles", X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Percent(58) };
        _eligibleFrame.Add(_eligibleTable, ButtonBar(eligibleBar), Legend());
        _activeFrame = new FrameView { Title = "Active roles", X = 0, Y = Pos.Bottom(_eligibleFrame), Width = Dim.Fill(), Height = Dim.Fill() };
        _activeFrame.Add(_activeTable, ButtonBar(activeBar));
        _pimTab = new View { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(), CanFocus = true };
        _pimTab.Add(_eligibleFrame, _activeFrame);

        _tapFrame = new FrameView { Title = "Tracked users", X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill() };
        _tapFrame.Add(_tapTable, ButtonBar(tapBar));
        _tapTab = new View { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(), CanFocus = true, Visible = false };
        _tapTab.Add(_tapFrame);
        _appsFrame = new FrameView { Title = "Tracked apps", X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Percent(50) };
        _appsFrame.Add(_appsTable, ButtonBar(appsBar));
        _grantsFrame = new FrameView { Title = "Admin consent", X = 0, Y = Pos.Bottom(_appsFrame), Width = Dim.Fill(), Height = Dim.Fill() };
        _grantsFrame.Add(_grantsTable, ButtonBar(grantsBar));
        _consentTab = new View { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(), CanFocus = true, Visible = false };
        _consentTab.Add(_appsFrame, _grantsFrame);
        _pimStops = [[_eligibleTable], eligibleBar, [_activeTable], activeBar];
        _tapStops = [[_tapTable], tapBar];
        _consentStops = [[_appsTable], appsBar, [_grantsTable], grantsBar];

        _pimTabLabel = TabLabel(StartTab.Pim, X: 1);
        _tapTabLabel = TabLabel(StartTab.Tap, X: Pos.Right(_pimTabLabel) + 1);
        _consentTabLabel = TabLabel(StartTab.Consent, X: Pos.Right(_tapTabLabel) + 1);
        var tabHint = new Label { X = Pos.Right(_consentTabLabel) + 2, Y = 1, CanFocus = false, Text = "Tab ⇄ switch tab" };
        tabHint.SetScheme(Colored(new Color(ColorName16.DarkGray)));
        var content = new View { X = 0, Y = 2, Width = Dim.Fill(), Height = Dim.Fill(LogHeight + 1), CanFocus = true };
        content.Add(_pimTab, _tapTab, _consentTab);

        var logFrame = new FrameView { Title = "Activity", X = 0, Y = Pos.AnchorEnd(LogHeight + 1), Width = Dim.Fill(), Height = LogHeight };
        _logView = new ListView { Width = Dim.Fill(), Height = Dim.Fill(), CanFocus = true };
        _logView.SetSource(_log);
        logFrame.Add(_logView);

        _f2 = Shortcut(Key.F2, "Activate", () => Dispatch(ActivatePim, IssueTap, GrantConsent));
        _f3 = Shortcut(Key.F3, "Deactivate", () => Dispatch(DeactivatePim, DeleteTap, RevokeConsent));
        _f4 = Shortcut(Key.F4, "Favorites", () => Dispatch(CheckFavorites, AddUsers, AddApps));
        _f6 = Shortcut(Key.F6, "Clear", () => Dispatch(ClearPimChecks, DiscoverUsers, ClearConsentChecks));
        _f7 = Shortcut(Key.F7, "Untrack", () => Dispatch(() => { }, RemoveUsers, UntrackApp));
        _f9 = Shortcut(Key.F9, "Save", () => Dispatch(() => { }, SaveUsersToConfig, () => { }));
        _update = Shortcut(Key.U.WithCtrl, "Update", UpdateNow);
        _statusBar = new StatusBar(
        [
            // Global keys first, then tab-specific actions; F7/F9 are last because they are hidden on some tabs (hidden
            // items keep their space). The update offer is inserted first only once there is one (ApplyUpdateCheck).
            Shortcut(Key.F1, "Help", () => Dialogs.Help(_app, _ctx.Demo)),
            Shortcut(Key.Q.WithCtrl, "Quit", () => _app.RequestStop()),
            Shortcut(Key.F5, "Refresh", () => Dispatch(() => RefreshPim(), () => RefreshTap(), () => RefreshConsent())),
            _f2, _f3, _f4, _f6, _f7, _f9,
        ]);

        Add(_header, _spinner, _status, _pimTabLabel, _tapTabLabel, _consentTabLabel, tabHint, content, logFrame, _statusBar);

        KeyDown += (_, key) =>
        {
            if (key == Key.PageDown.WithCtrl) { SwitchTab(1); key.Handled = true; }
            else if (key == Key.PageUp.WithCtrl) { SwitchTab(-1); key.Handled = true; }
        };
        // Tab would otherwise cycle focus through every view; in the cockpit it switches tabs and arrows move within a tab.
        _app.Keyboard.KeyDown += OnAppKeyDown;
        WireNavigation(_pimStops);
        WireNavigation(_tapStops);
        WireNavigation(_consentStops);
        _logView.KeyDown += (_, key) =>
        {
            if (key == Key.CursorUp && _logView.SelectedItem is not > 0) { CurrentStops[^1][0].SetFocus(); key.Handled = true; }
        };

        // Focus is shown with text colour/style only; no inverted backgrounds for the focused section, button or row.
        SetScheme(Flat(GetScheme()));
        foreach (var table in new[] { _eligibleTable, _activeTable, _tapTable, _appsTable, _grantsTable })
        {
            table.SetScheme(Flat(GetScheme(), focusStyle: RowCursorStyle));
            // Headers use the focus attribute of the focused table: bold only, the underline is the row cursor's.
            table.Style.HeaderScheme = Flat(GetScheme());
        }
        ConfigureEligibleTable();
        ConfigureActiveTable();
        ConfigureTapTable();
        ConfigureConsentTables();
        UpdateHeader();
        UpdateTabStrip();
        UpdateShortcuts();

        _app.TimedEvents?.Add(TimeSpan.FromSeconds(30), () =>
        {
            // Remaining-time columns are computed at draw time; periodic redraw keeps them current.
            _eligibleTable.SetNeedsDraw();
            _activeTable.SetNeedsDraw();
            _tapTable.SetNeedsDraw();
            UpdateHeader();
            var now = DateTimeOffset.Now;
            var idle = _refreshing == 0 && !_acting;
            if (idle && _pimRefreshed is { } p && now - p > AutoRefresh) RefreshPim(quiet: true);
            else if (idle && _tapRefreshed is { } t && now - t > AutoRefresh) RefreshTap(quiet: true);
            else if (idle && _consentRefreshed is { } c && now - c > AutoRefresh) RefreshConsent(quiet: true);
            CheckForUpdate();
            return true;
        });

        Log(ctx.Demo ? "Demo mode — data is simulated, nothing is sent to a tenant." : $"Signed in as {ctx.Identity}. Press F1 for help.");
        if (ctx.UpdatedFrom is { } from) Log($"✔ Updated AccessDeck from v{from} to v{ctx.Updater?.CurrentVersion ?? Options.AppVersion}.");
        if (ctx.Updater is { } updater)
        {
            Later(TimeSpan.Zero, () => _ = Task.Run(() =>
            {
                var removed = updater.Cleanup();
                if (removed.Count > 0) Log($"Removed previous version(s) left by an update: {string.Join(", ", removed)}.");
            }));
            _nextUpdateCheck = DateTimeOffset.UtcNow + ctx.UpdateCheckDelay;
            Later(ctx.UpdateCheckDelay, CheckForUpdate);
        }
        // Start on the configured tab's first table (the default focus would otherwise land on the last focusable view).
        Later(TimeSpan.Zero, () =>
        {
            if (ctx.Config.StartTab == StartTab.Pim) _eligibleTable.SetFocus();
            else ShowTab(ctx.Config.StartTab);
        });
        RefreshPim();
        RefreshTap();
    }

    private void Dispatch(Action pim, Action tap, Action consent)
        => (_tab switch { StartTab.Tap => tap, StartTab.Consent => consent, _ => pim })();

    private void SwitchTab(int step) => ShowTab((StartTab)(((int)_tab + step + 3) % 3));

    private void ShowTab(StartTab tab)
    {
        if (tab == _tab) return;
        _tab = tab;
        // Hidden views cannot take focus, so arrow/focus navigation stays inside the visible tab.
        _pimTab.Visible = tab == StartTab.Pim;
        _tapTab.Visible = tab == StartTab.Tap;
        _consentTab.Visible = tab == StartTab.Consent;
        CurrentStops[0][0].SetFocus();
        UpdateTabStrip();
        UpdateShortcuts();
        UpdateHeader();
        if (tab == StartTab.Consent && !_consentLoaded) RefreshConsent();
    }

    private static string TabText(StartTab tab) => tab switch
    {
        StartTab.Tap => "Temporary Access Pass",
        StartTab.Consent => "App consent",
        _ => "PIM roles",
    };

    private Label TabLabel(StartTab tab, Pos X)
    {
        var label = new Label { X = X, Y = 1, CanFocus = false, Text = $" {TabText(tab)} " };
        label.MouseEvent += (_, mouse) =>
        {
            if (!mouse.Flags.HasFlag(MouseFlags.LeftButtonClicked) && !mouse.Flags.HasFlag(MouseFlags.LeftButtonPressed)) return;
            ShowTab(tab);
            mouse.Handled = true;
        };
        return label;
    }

    private void UpdateTabStrip()
    {
        var b = GetScheme();
        var active = new Attribute(new Color(ColorName16.BrightCyan), b.Normal.Background, TextStyle.Bold | TextStyle.Underline);
        var inactive = new Attribute(new Color(ColorName16.Gray), b.Normal.Background);
        foreach (var (label, tab) in new[] { (_pimTabLabel, StartTab.Pim), (_tapTabLabel, StartTab.Tap), (_consentTabLabel, StartTab.Consent) })
        {
            label.SetScheme(b with { Normal = tab == _tab ? active : inactive });
            label.Text = tab == _tab ? $"▸ {TabText(tab)} " : $" {TabText(tab)} ";
        }
    }

    /// <summary>The window scheme with a different foreground colour (for labels created before first draw).</summary>
    private Scheme Colored(Color fg) => Flat(GetScheme(), fg);

    private const TextStyle RowCursorStyle = TextStyle.Bold | TextStyle.Underline;

    /// <summary>
    /// A scheme that never changes the background: focus/active/highlight states only change the text (bright, bold),
    /// so the focused section or table row is not drawn as an inverted block.
    /// </summary>
    private static Scheme Flat(Scheme s, Color? fg = null, TextStyle focusStyle = TextStyle.Bold)
    {
        var bg = s.Normal.Background;
        var normal = new Attribute(fg ?? s.Normal.Foreground, bg);
        var focus = new Attribute(fg ?? new Color(ColorName16.White), bg, focusStyle);
        var hot = new Attribute(s.HotNormal.Foreground, bg);
        return s with
        {
            Normal = normal, Focus = focus, Active = normal, Highlight = normal,
            HotNormal = hot, HotActive = hot, HotFocus = new Attribute(new Color(ColorName16.BrightYellow), bg, focusStyle),
        };
    }

    private static readonly Color DirectoryColor = new(ColorName16.BrightMagenta);
    private static readonly Color AzureColor = new(ColorName16.BrightCyan);
    private static readonly Color ActiveColor = new(ColorName16.BrightGreen);
    private static readonly Color PendingColor = new(ColorName16.BrightYellow);
    private static readonly Color InactiveColor = new(ColorName16.DarkGray);

    /// <summary>Colour key shown at the right of the eligible roles button bar.</summary>
    private View Legend()
    {
        (string Text, Color Fg)[] items =
        [
            ("Directory", DirectoryColor), ("Azure", AzureColor),
            ("● active", ActiveColor), ("◐ requested", PendingColor), ("○ not active", InactiveColor),
        ];
        var width = items.Sum(i => i.Text.Length + 2);
        var legend = new View { X = Pos.AnchorEnd(width), Y = Pos.AnchorEnd(1), Width = width, Height = 1, CanFocus = false };
        View? previous = null;
        foreach (var (text, fg) in items)
        {
            var label = new Label { X = previous is null ? 0 : Pos.Right(previous) + 2, Y = 0, CanFocus = false, Text = text };
            label.SetScheme(Colored(fg));
            legend.Add(label);
            previous = label;
        }
        return legend;
    }

    private Shortcut Shortcut(Key key, string text, Action action)
        => new(key, text, action, "") { BindKeyToApplication = true };

    private void UpdateShortcuts()
    {
        _f2.Title = _tab switch { StartTab.Tap => "Issue", StartTab.Consent => "Grant", _ => "Activate" };
        _f3.Title = _tab switch { StartTab.Tap => "Delete", StartTab.Consent => "Revoke", _ => "Deactivate" };
        _f4.Title = _tab switch { StartTab.Tap => "Add", StartTab.Consent => "Add apps", _ => "Favorites" };
        _f6.Title = _tab == StartTab.Tap ? "Discover" : "Clear";
        _f7.Visible = _tab != StartTab.Pim;
        _f9.Visible = _tab == StartTab.Tap;
        SetNeedsLayout();
    }

    #region Navigation

    private View[][] CurrentStops => _tab switch { StartTab.Tap => _tapStops, StartTab.Consent => _consentStops, _ => _pimStops };

    private void OnAppKeyDown(object? sender, Key key)
    {
        // Only while the cockpit itself is on top; dialogs keep normal Tab focus navigation.
        if (_closed || !ReferenceEquals(_app.TopRunnable, this)) return;
        if (key == Key.Tab || key == Key.F8) { SwitchTab(1); key.Handled = true; }
        else if (key == Key.Tab.WithShift) { SwitchTab(-1); key.Handled = true; }
    }

    private static Button Btn(string title, Action action)
    {
        var button = new Button { Title = title, ShadowStyle = ShadowStyles.None };
        button.Accepting += (_, e) =>
        {
            e.Handled = true;
            // A mouse click may not move focus; focus the button so actions resolve the current row of its own table.
            button.SetFocus();
            action();
        };
        return button;
    }

    private static View ButtonBar(Button[] buttons)
    {
        var bar = new View { X = 0, Y = Pos.AnchorEnd(1), Width = Dim.Fill(), Height = 1, CanFocus = true };
        for (var i = 0; i < buttons.Length; i++)
        {
            buttons[i].X = i == 0 ? 0 : Pos.Right(buttons[i - 1]) + 1;
            buttons[i].Y = 0;
        }
        bar.Add(buttons);
        return bar;
    }

    /// <summary>
    /// ↑/↓ move through table rows and, past the first/last row, to the previous/next stop; ←/→ move along a button bar.
    /// Down from the last stop focuses the activity log.
    /// </summary>
    private void WireNavigation(View[][] stops)
    {
        for (var s = 0; s < stops.Length; s++)
        {
            for (var c = 0; c < stops[s].Length; c++)
            {
                var (stop, col, view) = (s, c, stops[s][c]);
                view.KeyDown += (_, key) =>
                {
                    var arrow = key == Key.CursorUp || key == Key.CursorDown || key == Key.CursorLeft || key == Key.CursorRight;
                    if (!arrow) return;
                    View? target = null;
                    if (key == Key.CursorDown && AtEdge(view, down: true))
                        target = stop + 1 < stops.Length ? stops[stop + 1][0] : _logView;
                    else if (key == Key.CursorUp && AtEdge(view, down: false) && stop > 0)
                        target = stops[stop - 1][0];
                    else if (view is Button && key == Key.CursorLeft && col > 0)
                        target = stops[stop][col - 1];
                    else if (view is Button && key == Key.CursorRight && col + 1 < stops[stop].Length)
                        target = stops[stop][col + 1];
                    target?.SetFocus();
                    // Buttons swallow arrows (and ↑ on the first row of a tab) so focus never leaves the tab through default navigation.
                    var top = key == Key.CursorUp && stop == 0 && AtEdge(view, down: false);
                    if (target is not null || view is Button || top) key.Handled = true;
                };
            }
        }
    }

    private static bool AtEdge(View view, bool down)
    {
        if (view is not TableView table) return true;
        var rows = table.Table?.Rows ?? 0;
        var row = table.Value?.SelectedCell.Y ?? -1;
        return rows == 0 || (down ? row >= rows - 1 : row <= 0);
    }

    #endregion

    private void UpdateHeader()
    {
        var refreshed = (_tab switch { StartTab.Tap => _tapRefreshed, StartTab.Consent => _consentRefreshed, _ => _pimRefreshed }) is { } r
            ? $" │ refreshed {r:HH:mm:ss}" : "";
        _header.Text = $" {_ctx.Identity} │ {_ctx.Connections}{refreshed}";
    }

    #region Tables

    private static TableView CreateTable() => new()
    {
        X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(),
        FullRowSelect = true, MultiSelect = false, CanFocus = true,
        Style = new TableStyle
        {
            ExpandLastColumn = true,
            ShowHorizontalBottomLine = false,
            ShowHorizontalHeaderOverline = false,
            ShowVerticalCellLines = false,
            ShowVerticalHeaderLines = false,
            ShowVerticalCellLineForFirstColumn = false,
            ShowVerticalCellLineForLastColumn = false,
            AlwaysShowHeaders = true,
        },
    };

    /// <summary>Space/Enter toggle the current row, Ctrl+A toggles all rows.</summary>
    private void WireChecks<T>(TableView table, Func<List<T>> rows, Func<T, bool> get, Action<T, bool> set, Action? changed = null)
    {
        void Toggle()
        {
            var list = rows();
            var row = table.Value?.SelectedCell.Y ?? -1;
            if (row < 0 || row >= list.Count) return;
            set(list[row], !get(list[row]));
            if (row + 1 < list.Count) table.SetSelection(0, row + 1, false, null!);
            table.SetNeedsDraw();
            changed?.Invoke();
        }

        table.KeyDown += (_, key) =>
        {
            if (key == Key.Space) { Toggle(); key.Handled = true; }
            else if (key == Key.A.WithCtrl)
            {
                var list = rows();
                var all = list.Count > 0 && list.All(get);
                foreach (var item in list) set(item, !all);
                table.SetNeedsDraw();
                changed?.Invoke();
                key.Handled = true;
            }
        };
        table.Accepting += (_, e) => { Toggle(); e.Handled = true; };
    }

    private static string Check(bool value) => value ? "[x]" : "[ ]";

    private static Scheme Tint(TableView table, Color fg) => Flat(table.GetScheme(), fg, RowCursorStyle);

    private void ConfigureEligibleTable()
    {
        WireChecks(_eligibleTable, () => _eligible, r => r.Selected, (r, v) => r.Selected = v, UpdateFrameTitles);
        _eligibleTable.Style.RowColorGetter = args =>
        {
            if (args.RowIndex < 0 || args.RowIndex >= _eligible.Count) return null!;
            var r = _eligible[args.RowIndex];
            if (r.Selected) return Tint(_eligibleTable, PendingColor);
            if (r.ActiveAssignment is not null) return Tint(_eligibleTable, ActiveColor);
            return null!;
        };
        ColorColumn(_eligibleTable, EligibleTypeColumn, row => row < _eligible.Count ? KindColor(_eligible[row]) : null);
        ColorColumn(_eligibleTable, EligibleStateColumn, row => row < _eligible.Count ? StateOf(_eligible[row]).Color : null);
        SetEligibleSource();
    }

    private const int EligibleStateColumn = 1, EligibleTypeColumn = 3, ActiveTypeColumn = 1;

    private static Color KindColor(RoleBase role) => role.Kind == RoleKind.Entra ? DirectoryColor : AzureColor;

    /// <summary>Per-cell foreground colour; the background is never changed.</summary>
    private static void ColorColumn(TableView table, int column, Func<int, Color?> color)
    {
        table.Style.GetOrCreateColumnStyle(column).ColorGetter = args =>
        {
            if (args.RowIndex < 0 || color(args.RowIndex) is not { } fg) return args.RowScheme;
            return Flat(args.RowScheme, fg, RowCursorStyle);
        };
    }

    /// <summary>Activation state of an eligible role as shown in the State column.</summary>
    private (string Text, Color Color) StateOf(EligibleRole r)
    {
        if (r.ActiveAssignment is { } a)
            return (a.IsActivated ? $"● ACTIVE · {Format.Remaining(a.End, DateTimeOffset.UtcNow)} left" : "● ACTIVE · permanent", ActiveColor);
        if (_requested.TryGetValue(r.Key, out var req))
            return (req.Status.Contains("Approval", StringComparison.OrdinalIgnoreCase) ? "◐ awaiting approval" : "◐ activating…", PendingColor);
        return ("○ not active", InactiveColor);
    }

    private void SetEligibleSource()
    {
        _eligibleTable.Table = new EnumerableTableSource<EligibleRole>(_eligible, new Dictionary<string, Func<EligibleRole, object>>
        {
            [" "] = r => Check(r.Selected),
            ["State"] = r => StateOf(r).Text,
            ["★"] = r => r.Favorite ? "★" : "",
            ["Type"] = r => r.KindLabel,
            ["Role"] = r => r.RoleName,
            ["Scope"] = r => r.ScopeDisplay,
            ["Policy"] = r => r.Policy?.Summary ?? "…",
            ["Eligible until"] = r => r.End is null ? "permanent" : Format.Local(r.End),
        });
        _eligibleTable.Update();
    }

    private void ConfigureActiveTable()
    {
        WireChecks(_activeTable, () => _active, r => r.Selected, (r, v) => r.Selected = v, UpdateFrameTitles);
        _activeTable.Style.RowColorGetter = args =>
        {
            if (args.RowIndex < 0 || args.RowIndex >= _active.Count) return null!;
            var r = _active[args.RowIndex];
            if (r.Selected) return Tint(_activeTable, PendingColor);
            if (!r.IsActivated) return Tint(_activeTable, new Color(ColorName16.Gray));
            if (r.End is { } end && end - DateTimeOffset.UtcNow < TimeSpan.FromMinutes(30)) return Tint(_activeTable, new Color(ColorName16.BrightRed));
            return Tint(_activeTable, ActiveColor);
        };
        ColorColumn(_activeTable, ActiveTypeColumn, row => row < _active.Count ? KindColor(_active[row]) : null);
        SetActiveSource();
    }

    private void SetActiveSource()
    {
        _activeTable.Table = new EnumerableTableSource<ActiveRole>(_active, new Dictionary<string, Func<ActiveRole, object>>
        {
            [" "] = r => Check(r.Selected),
            ["Type"] = r => r.KindLabel,
            ["Role"] = r => r.RoleName,
            ["Scope"] = r => r.ScopeDisplay,
            ["Assignment"] = r => r.IsActivated ? "PIM activation" : r.MemberType == "Group" ? "Permanent (group)" : "Permanent",
            ["Since"] = r => Format.Local(r.Start),
            ["Until"] = r => r.End is null ? "—" : Format.Local(r.End),
            ["Remaining"] = r => Format.Remaining(r.End, DateTimeOffset.UtcNow),
        });
        _activeTable.Update();
    }

    private void ConfigureTapTable()
    {
        WireChecks(_tapTable, () => _tapRows, r => r.Selected, (r, v) => r.Selected = v, UpdateFrameTitles);
        _tapTable.Style.RowColorGetter = args =>
        {
            if (args.RowIndex < 0 || args.RowIndex >= _tapRows.Count) return null!;
            var r = _tapRows[args.RowIndex];
            if (r.Selected) return Tint(_tapTable, new Color(ColorName16.BrightYellow));
            return r.StateAt(DateTimeOffset.UtcNow) switch
            {
                TapState.Active when r.Tap?.End is { } end && end - DateTimeOffset.UtcNow < TimeSpan.FromMinutes(30) => Tint(_tapTable, new Color(ColorName16.BrightRed)),
                TapState.Active => Tint(_tapTable, new Color(ColorName16.BrightGreen)),
                TapState.NotYetValid => Tint(_tapTable, new Color(ColorName16.BrightCyan)),
                TapState.Unknown => Tint(_tapTable, new Color(ColorName16.Red)),
                _ => Tint(_tapTable, new Color(ColorName16.Gray)),
            };
        };
        SetTapSource();
    }

    private void SetTapSource()
    {
        static string State(TapUserRow r, DateTimeOffset now) => r.StateAt(now) switch
        {
            TapState.None => "No TAP",
            TapState.Active => "Active",
            TapState.NotYetValid => "Scheduled",
            TapState.Expired => "Expired",
            TapState.Used => "Used (one-time)",
            _ => r.Error is null ? "Unknown" : "Error",
        };
        _tapTable.Table = new EnumerableTableSource<TapUserRow>(_tapRows, new Dictionary<string, Func<TapUserRow, object>>
        {
            [" "] = r => Check(r.Selected),
            ["User"] = r => r.User.DisplayName,
            ["UPN"] = r => r.User.UserPrincipalName,
            ["TAP"] = r => State(r, DateTimeOffset.UtcNow),
            ["Valid from"] = r => r.Tap is { } t ? Format.Local(t.Start ?? t.Created) : "",
            ["Valid until"] = r => r.Tap is { } t ? Format.Local(t.End) : "",
            ["Remaining"] = r => r.StateAt(DateTimeOffset.UtcNow) switch
            {
                TapState.Active => Format.Remaining(r.Tap!.End, DateTimeOffset.UtcNow),
                TapState.NotYetValid when r.Tap!.Start is { } s => $"starts in {Format.Duration(s - DateTimeOffset.UtcNow)}",
                _ => "",
            },
            ["Usage"] = r => r.Tap is { } t ? t.UsableOnce ? "one-time" : "reusable" : "",
            ["Details"] = r => r.Error ?? (r.Tap is { } t && t.Created is { } c ? $"created {Format.Local(c)}" : ""),
        });
        _tapTable.Update();
    }

    /// <summary>A tracked app and its consent rows (one placeholder row when it has no admin consent or failed to load).</summary>
    private sealed record ConsentApp(TrackedApp App, List<ConsentRow> Rows)
    {
        public string? ClientId => Rows[0].ClientId;
        public string? Error => Rows[0].Error;
        public bool HasGrants => Rows[0].Permission is not null;
    }

    private const int GrantTypeColumn = 2;

    private bool IsSelected(ConsentApp a) => string.Equals(a.App.AppId, _selectedAppId, StringComparison.OrdinalIgnoreCase);

    private ConsentApp? SelectedApp => _consentApps.Find(IsSelected);

    private void ConfigureConsentTables()
    {
        // Space/Enter pick the app under the cursor (one at a time), so ↓ can move on to its grants without changing it.
        void SelectApp()
        {
            var row = _appsTable.Value?.SelectedCell.Y ?? -1;
            if (row < 0 || row >= _consentApps.Count) return;
            _selectedAppId = _consentApps[row].App.AppId;
            _appsTable.SetNeedsDraw();
            ShowSelectedApp();
        }
        _appsTable.KeyDown += (_, key) => { if (key == Key.Space) { SelectApp(); key.Handled = true; } };
        _appsTable.Accepting += (_, e) => { SelectApp(); e.Handled = true; };
        _appsTable.Style.RowColorGetter = args =>
        {
            if (args.RowIndex < 0 || args.RowIndex >= _consentApps.Count) return null!;
            var a = _consentApps[args.RowIndex];
            if (IsSelected(a)) return Tint(_appsTable, PendingColor);
            if (a.Error is not null) return Tint(_appsTable, new Color(ColorName16.Red));
            return a.HasGrants ? null! : Tint(_appsTable, new Color(ColorName16.Gray));
        };
        WireChecks(_grantsTable, () => _grantRows, r => r.Selected, (r, v) => r.Selected = v, UpdateFrameTitles);
        _grantsTable.Style.RowColorGetter = args =>
            args.RowIndex >= 0 && args.RowIndex < _grantRows.Count && _grantRows[args.RowIndex].Selected ? Tint(_grantsTable, PendingColor) : null!;
        // Application permissions act without a signed-in user, so they get the stronger (directory role) colour.
        ColorColumn(_grantsTable, GrantTypeColumn, row => row < _grantRows.Count
            ? _grantRows[row].Kind == PermissionKind.Application ? DirectoryColor : AzureColor
            : null);
        SetConsentSources();
    }

    /// <summary>Rebuilds the apps table from <see cref="_consentRows"/>, keeping the cursor and the selected app (else the app under the cursor).</summary>
    private void SetConsentSources()
    {
        var cursor = Math.Max(0, _appsTable.Value?.SelectedCell.Y ?? 0);
        _consentApps = _consentRows.GroupBy(r => r.App.AppId, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ConsentApp(g.First().App, g.ToList())).ToList();
        _appsTable.Table = new EnumerableTableSource<ConsentApp>(_consentApps, new Dictionary<string, Func<ConsentApp, object>>
        {
            [" "] = a => IsSelected(a) ? "(•)" : "( )",
            ["App"] = a => a.App.DisplayName,
            ["App ID"] = a => a.App.AppId,
            ["Admin consent"] = a =>
            {
                if (a.Error is { } e) return $"⚠ {e}";
                if (!a.HasGrants) return "no admin consent";
                var delegated = a.Rows.Count(r => r.Kind == PermissionKind.Delegated);
                var application = a.Rows.Count - delegated;
                return string.Join(" · ", new[] { delegated > 0 ? $"{delegated} delegated" : null, application > 0 ? $"{application} application" : null }.OfType<string>());
            },
        });
        _appsTable.Update();
        if (_consentApps.Count > 0)
        {
            cursor = Math.Min(cursor, _consentApps.Count - 1);
            _appsTable.SetSelection(0, cursor, false, null!);
            if (SelectedApp is null) _selectedAppId = _consentApps[cursor].App.AppId;
        }
        ShowSelectedApp();
    }

    /// <summary>Shows the grants of the selected app; checks stay on their rows, but only the shown ones are revoked.</summary>
    private void ShowSelectedApp()
    {
        _grantRows = SelectedApp is { HasGrants: true } a ? a.Rows : [];
        _grantsTable.Table = new EnumerableTableSource<ConsentRow>(_grantRows, new Dictionary<string, Func<ConsentRow, object>>
        {
            [" "] = r => Check(r.Selected),
            ["API"] = r => r.Api?.DisplayName ?? "",
            ["Type"] = r => r.Kind.ToString(),
            ["Permission"] = r => r.Permission!,
        });
        _grantsTable.Update();
        UpdateFrameTitles();
    }

    private void UpdateFrameTitles()
    {
        static string Checked(int selected) => selected > 0 ? $" · {selected} checked" : "";
        static string Kinds(IReadOnlyCollection<RoleBase> roles)
            => $"{roles.Count(r => r.Kind == RoleKind.Entra)} directory, {roles.Count(r => r.Kind == RoleKind.Azure)} Azure";
        var activeCount = _eligible.Count(r => r.ActiveAssignment is not null);
        _eligibleFrame.Title = $"Eligible roles ({_eligible.Count}: {Kinds(_eligible)}) · ● {activeCount} active · ○ {_eligible.Count - activeCount} not active" +
            Checked(_eligible.Count(r => r.Selected));
        _activeFrame.Title = $"Active roles ({_active.Count}: {Kinds(_active)}) · {_active.Count(r => r.IsActivated)} PIM activation(s), {_active.Count(r => !r.IsActivated)} permanent" +
            Checked(_active.Count(r => r.Selected));
        _tapFrame.Title = $"Tracked users ({_tapRows.Count})" + Checked(_tapRows.Count(r => r.Selected));
        _appsFrame.Title = $"Tracked apps ({_consentApps.Count}) · {_consentRows.Count(r => r.Permission is not null)} admin-consented permission(s)";
        _grantsFrame.Title = SelectedApp is { } app
            ? $"Admin consent · {app.App.DisplayName} ({_grantRows.Count})" + Checked(_grantRows.Count(r => r.Selected))
            : "Admin consent";
    }

    /// <summary>Checked rows, or the current row when nothing is checked and the table (or its button bar) has focus.</summary>
    private static List<T> Targets<T>(TableView table, List<T> rows, Func<T, bool> selected)
    {
        var picked = rows.Where(selected).ToList();
        if (picked.Count > 0) return picked;
        var row = table.Value?.SelectedCell.Y ?? -1;
        var focused = table.HasFocus || table.SuperView?.HasFocus == true;
        return focused && row >= 0 && row < rows.Count ? [rows[row]] : [];
    }

    #endregion

    #region Background work

    public void Log(string message)
    {
        void Append()
        {
            _log.Add($"{DateTime.Now:HH:mm:ss}  {message}");
            while (_log.Count > 500) _log.RemoveAt(0);
            _logView.SelectedItem = _log.Count - 1;
        }
        if (Environment.CurrentManagedThreadId == _app.MainThreadId) Append(); else Ui(Append);
    }

    private void Ui(Action action)
    {
        if (_closed) return;
        try { _app.Invoke(action); }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NullReferenceException) { }
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread after <paramref name="delay"/> unless the window has closed.</summary>
    private void Later(TimeSpan delay, Action action)
        => _app.TimedEvents?.Add(delay, () => { if (!_closed) action(); return false; });

    protected override void Dispose(bool disposing)
    {
        _closed = true;
        try { _lifetime.Cancel(); }
        catch (AggregateException) { }
        try { _app.Keyboard.KeyDown -= OnAppKeyDown; }
        catch (Exception ex) when (ex is ObjectDisposedException or NullReferenceException) { }
        if (disposing && _update.SuperView is null) _update.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Runs a refresh off the UI thread with the header spinner. Refreshes never block user actions.</summary>
    private void RunBackground(string label, Func<CancellationToken, Task> work)
    {
        _refreshing++;
        _spinner.Visible = true;
        _status.Text = label;
        var ct = _lifetime.Token;
        _ = Task.Run(async () =>
        {
            try { await work(ct); }
            catch (Exception ex) { Log($"✖ {label.TrimEnd('…')} failed: {ex.Message}"); }
            finally
            {
                Ui(() =>
                {
                    _refreshing--;
                    if (_refreshing == 0) { _spinner.Visible = false; _status.Text = ""; }
                    UpdateHeader();
                });
            }
        });
    }

    /// <summary>
    /// Runs a user action off the UI thread behind a modal progress dialog, so it is obvious that it is running and
    /// nothing else can be started meanwhile. Returns the result, or null when the action threw (already reported) or
    /// was cancelled (<paramref name="cancellable"/>: Esc in the progress dialog).
    /// </summary>
    private T? RunAction<T>(string label, Func<CancellationToken, Task<T>> work, bool cancellable = false) where T : class
    {
        if (_acting) { Log("Another action is still running; wait for it to finish."); return null; }
        _acting = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            var task = Task.Run(() => work(cts.Token));
            Dialogs.Wait(_app, label, task, cancellable ? cts : null);
            try { return task.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Log($"{label.TrimEnd('…')} cancelled.");
                return null;
            }
            catch (Exception ex)
            {
                // Update errors are written for the user; for anything else the innermost cause is the useful part.
                var error = ex is UpdateException ? ex.Message : ex.GetBaseException().Message;
                Log($"✖ {label.TrimEnd('…')} failed: {(ex is UpdateException ? error.Split('\n')[0] : error)}");
                MessageBox.ErrorQuery(_app, "Action failed", $"{label.TrimEnd('…')} failed:\n\n{error}", "_OK");
                return null;
            }
        }
        finally { _acting = false; }
    }

    /// <summary>Logs one line per result plus a summary, e.g. "Activation: 2 of 2 succeeded".</summary>
    private void LogResults(string action, IReadOnlyList<ActionResult> results)
    {
        foreach (var r in results) Log($"{(r.Success ? "✔" : "✖")} {r.Target}: {r.Status}{(string.IsNullOrEmpty(r.Detail) ? "" : $" — {r.Detail}")}");
        var ok = results.Count(r => r.Success);
        Log($"{(ok == results.Count ? "✔" : "✖")} {action}: {ok} of {results.Count} succeeded{(ok == results.Count ? "" : $", {results.Count - ok} failed")}.");
    }

    #endregion

    #region Update

    /// <summary>Starts a background update check when one is due (the updater throttles GitHub requests across launches).</summary>
    private void CheckForUpdate()
    {
        if (_ctx.Updater is not { } updater || !_ctx.Config.UpdateCheck || _checkingUpdate || _closed || DateTimeOffset.UtcNow < _nextUpdateCheck) return;
        _checkingUpdate = true;
        var ct = _lifetime.Token;
        _ = Task.Run(async () =>
        {
            UpdateCheckResult result;
            try { result = await updater.CheckAsync(ct); }
            catch (Exception ex) { result = new UpdateCheckResult(UpdateCheckStatus.Failed, DateTimeOffset.UtcNow + UpdateService.CheckInterval, Error: ex.Message); }
            Ui(() => ApplyUpdateCheck(result));
        });
    }

    private void ApplyUpdateCheck(UpdateCheckResult result)
    {
        _checkingUpdate = false;
        _nextUpdateCheck = result.NextCheck;
        if (result is { Status: UpdateCheckStatus.Available, Tag: { } tag } && tag != _offeredTag)
        {
            _offeredTag = tag;
            _offeredNotes = result.NotesUrl;
            _update.Title = $"Update to {tag}";
            // Its Ctrl+U application binding is registered when it joins the status bar.
            if (_update.SuperView is null) _statusBar.AddShortcutAt(0, _update);
            SetNeedsLayout();
            Log($"AccessDeck {tag} is available (you have v{_ctx.Updater!.CurrentVersion}). Press Ctrl+U to update and restart.");
        }
        else if (result.Status == UpdateCheckStatus.Failed && !_updateFailureLogged)
        {
            // Once per session: a network that blocks GitHub shouldn't fill the log.
            _updateFailureLogged = true;
            Log($"⚠ Couldn't check for AccessDeck updates: {result.Error}");
        }
    }

    /// <summary>Ctrl+U: confirm, then download, verify and install the offered release, and restart into it.</summary>
    private void UpdateNow()
    {
        if (_ctx.Updater is not { } updater || _offeredTag is not { } tag || _closed || _acting || !ReferenceEquals(_app.TopRunnable, this)) return;
        var message = $"Update AccessDeck from v{updater.CurrentVersion} to {tag}?\n\n" +
            $"Release notes: {_offeredNotes ?? UpdateService.ReleasesPage}\n\n" +
            "The release is downloaded from GitHub, its SHA-256 is verified and it replaces this exe.\n" +
            "AccessDeck then restarts in this terminal; you may have to sign in again.";
        if (!Dialogs.Confirm(_app, "Update AccessDeck", message, "_Update and restart")) return;
        if (RunAction($"Downloading AccessDeck {tag}…", ct => updater.PrepareAsync(tag, ct), cancellable: true) is not { } restart) return;
        Restart = restart;
        Log($"✔ AccessDeck {restart.ToVersion} is installed; restarting…");
        _app.RequestStop();
    }

    #endregion

    #region PIM actions

    private void RefreshPim(bool quiet = false, Action? then = null)
    {
        RunBackground("Loading roles…", async ct =>
        {
            var snap = await _ctx.Pim.LoadAsync(ct);
            Ui(() =>
            {
                ApplySnapshot(snap);
                if (!quiet) Log($"PIM: {snap.Eligible.Count} eligible, {snap.Active.Count(a => a.IsActivated)} activated, {snap.Active.Count(a => !a.IsActivated)} permanent.");
                foreach (var w in snap.Warnings) Log($"⚠ {w}");
                then?.Invoke();
            });
            var pending = snap.Eligible.Where(e => e.Policy is null).ToList();
            if (pending.Count > 0)
            {
                await _ctx.Pim.LoadPoliciesAsync(pending, ct);
                Ui(() => _eligibleTable.SetNeedsDraw());
                var failed = pending.FirstOrDefault(p => p.Policy?.Error is not null);
                if (failed is not null) Log($"⚠ Some role policies could not be read ({failed.Policy!.Error}); durations are not pre-validated.");
            }
        });
    }

    private void ApplySnapshot(PimSnapshot snap)
    {
        var checkedEligible = _eligible.Where(e => e.Selected).Select(e => e.Key).ToHashSet();
        var checkedActive = _active.Where(a => a.Selected).Select(a => a.Key + a.AssignmentType).ToHashSet();
        var policies = _eligible.Where(e => e.Policy is { Error: null }).ToDictionary(e => e.Key, e => e.Policy);
        foreach (var e in snap.Eligible)
        {
            e.Selected = checkedEligible.Contains(e.Key) && e.ActiveAssignment is null;
            e.Policy ??= policies.GetValueOrDefault(e.Key);
        }
        foreach (var a in snap.Active) a.Selected = checkedActive.Contains(a.Key + a.AssignmentType) && a.IsActivated;

        // Requests stay "◐" until PIM reports the assignment (approval can take hours; provisioning a few minutes).
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, (status, at)) in _requested.ToList())
        {
            var limit = status.Contains("Approval", StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(10);
            if (snap.Eligible.Any(e => e.Key == key && e.ActiveAssignment is not null) || now - at > limit) _requested.Remove(key);
        }

        _eligible = snap.Eligible;
        _active = snap.Active;
        _pimRefreshed = DateTimeOffset.Now;
        SetEligibleSource();
        SetActiveSource();
        UpdateFrameTitles();
        UpdateHeader();
    }

    private void ActivatePim()
    {
        var roles = Targets(_eligibleTable, _eligible, r => r.Selected);
        if (roles.Count == 0) { Log("Check one or more eligible roles (Space) or press F4 for favorites, then F2."); return; }
        var already = roles.Where(r => r.ActiveAssignment is not null).ToList();
        roles = roles.Except(already).ToList();
        if (already.Count > 0) Log($"Skipping {already.Count} role(s) that are already active.");
        if (roles.Count == 0) return;

        var request = Dialogs.Activate(_app, roles, _ctx.Config.Defaults);
        if (request is null) return;
        Log($"Activating {roles.Count} role(s) for {Format.Duration(request.Duration)}…");
        var results = RunAction($"Activating {roles.Count} role(s)…", ct => _ctx.Pim.ActivateAsync(roles, request, ct));
        if (results is null) return;
        LogResults("Activation", results);
        foreach (var (role, result) in roles.Zip(results))
        {
            role.Selected = result.Success ? false : role.Selected;
            if (result.Success && result.Status != "AlreadyActive") _requested[role.Key] = (result.Status, DateTimeOffset.UtcNow);
        }
        SetEligibleSource();
        UpdateFrameTitles();
        Dialogs.Results(_app, "Activation results", results);
        RefreshPim(quiet: true);
        // PIM activations can take a few seconds to show up as assignment instances.
        Later(TimeSpan.FromSeconds(15), () => RefreshPim(quiet: true));
        Later(TimeSpan.FromSeconds(60), () => RefreshPim(quiet: true));
    }

    private void DeactivatePim()
    {
        var roles = Targets(_activeTable, _active, r => r.Selected);
        if (roles.Count == 0) { Log("Check one or more active roles in the lower table, then F3."); return; }
        var permanent = roles.Where(r => !r.IsActivated).ToList();
        if (permanent.Count > 0) Log($"Skipping {permanent.Count} permanent assignment(s); only PIM activations can be deactivated.");
        roles = roles.Except(permanent).ToList();
        if (roles.Count == 0) return;
        var names = string.Join("\n", roles.Take(10).Select(r => $"• {r.RoleName} — {r.ScopeDisplay}"));
        if (!Dialogs.Confirm(_app, "Deactivate roles", $"Deactivate {roles.Count} role(s)?\n\n{names}", "_Deactivate")) return;

        var results = RunAction($"Deactivating {roles.Count} role(s)…", ct => _ctx.Pim.DeactivateAsync(roles, ct));
        if (results is null) return;
        LogResults("Deactivation", results);
        if (results.Any(r => !r.Success)) Dialogs.Results(_app, "Deactivation results", results);
        RefreshPim(quiet: true);
        Later(TimeSpan.FromSeconds(10), () => RefreshPim(quiet: true));
    }

    private void CheckFavorites()
    {
        var favorites = _eligible.Where(e => e.Favorite && e.ActiveAssignment is null).ToList();
        if (favorites.Count == 0) { Log("No inactive favorite roles (favorites are the roles listed in the config file or given with --role / --azure-role)."); return; }
        var all = favorites.All(f => f.Selected);
        foreach (var f in favorites) f.Selected = !all;
        _eligibleTable.SetNeedsDraw();
        UpdateFrameTitles();
        if (!all) Log($"Checked {favorites.Count} favorite role(s); press F2 to activate.");
    }

    private void ClearPimChecks()
    {
        foreach (var e in _eligible) e.Selected = false;
        foreach (var a in _active) a.Selected = false;
        _eligibleTable.SetNeedsDraw();
        _activeTable.SetNeedsDraw();
        UpdateFrameTitles();
    }

    #endregion

    #region TAP actions

    private void RefreshTap(bool quiet = false)
    {
        var users = _ctx.State.TrackedTapUsers.ToList();
        RunBackground("Loading TAPs…", async ct =>
        {
            users = await ResolveUpnOnlyUsersAsync(users, ct);
            var rows = await _ctx.Tap.LoadAsync(users, ct);
            Ui(() =>
            {
                var checkedIds = _tapRows.Where(r => r.Selected).Select(r => r.User.Id).ToHashSet();
                foreach (var r in rows) r.Selected = checkedIds.Contains(r.User.Id);
                _tapRows = rows.OrderBy(r => r.StateAt(DateTimeOffset.UtcNow) switch { TapState.Active => 0, TapState.NotYetValid => 1, TapState.Unknown => 2, _ => 3 })
                    .ThenBy(r => r.User.DisplayName).ToList();
                _tapRefreshed = DateTimeOffset.Now;
                SetTapSource();
                UpdateFrameTitles();
                UpdateHeader();
                if (!quiet)
                {
                    var now = DateTimeOffset.UtcNow;
                    Log($"TAP: {rows.Count} tracked user(s), {rows.Count(r => r.StateAt(now) == TapState.Active)} with an active TAP." +
                        (rows.Count == 0 ? " Use Add users (F4) or Discover (F6)." : ""));
                }
                var errors = rows.Where(r => r.Error is not null).ToList();
                if (errors.Count > 0) Log($"⚠ TAP status unavailable for {errors.Count} user(s): {errors[0].Error}");
            });
        });
    }

    /// <summary>Users added by UPN only (e.g. from "tap.users") are looked up once to get their object id and display name.</summary>
    private async Task<List<TrackedUser>> ResolveUpnOnlyUsersAsync(List<TrackedUser> users, CancellationToken ct)
    {
        var replaced = new Dictionary<TrackedUser, TrackedUser>();
        foreach (var u in users.Where(u => !Guid.TryParse(u.Id, out _) && u.Id.Contains('@')))
        {
            try
            {
                var hit = (await _ctx.Tap.SearchUsersAsync(u.UserPrincipalName, ct))
                    .FirstOrDefault(x => x.UserPrincipalName.Equals(u.UserPrincipalName, StringComparison.OrdinalIgnoreCase));
                if (hit is not null) replaced[u] = hit;
            }
            catch (Exception ex) { Log($"⚠ Could not look up {u.UserPrincipalName}: {ex.Message}"); }
        }
        if (replaced.Count == 0) return users;
        Ui(() =>
        {
            var list = _ctx.State.TrackedTapUsers;
            for (var i = 0; i < list.Count; i++)
                if (replaced.TryGetValue(list[i], out var resolved)) list[i] = resolved;
            SaveState();
        });
        return users.Select(u => replaced.GetValueOrDefault(u, u)).ToList();
    }

    private void IssueTap()
    {
        var rows = Targets(_tapTable, _tapRows, r => r.Selected);
        if (rows.Count == 0) { Log("Check one or more users (Space), then F2."); return; }
        var request = Dialogs.IssueTap(_app, rows, _ctx.Config.Tap);
        if (request is null) return;
        var now = DateTimeOffset.UtcNow;
        var live = rows.Where(r => r.StateAt(now) is TapState.Active or TapState.NotYetValid).ToList();
        if (live.Count > 0 && !Dialogs.Confirm(_app, "Replace TAPs",
                $"{live.Count} user(s) have a TAP that is still valid or scheduled:\n\n{string.Join("\n", live.Take(10).Select(r => $"• {r.User.UserPrincipalName} (until {Format.Local(r.Tap?.End)})"))}\n\nReplace them?",
                "_Replace"))
            return;

        var users = rows.Select(r => r.User).ToList();
        Log($"Issuing TAP for {users.Count} user(s), lifetime {Format.Duration(TimeSpan.FromMinutes(request.LifetimeMinutes))}{(request.UsableOnce ? ", one-time" : "")}…");
        var results = RunAction($"Issuing TAP for {users.Count} user(s)…", ct => _ctx.Tap.IssueAsync(users, request, ct));
        if (results is null) return;
        // Codes are intentionally not logged.
        foreach (var r in results) Log($"{(r.Success ? "✔" : "✖")} {r.User.UserPrincipalName}: {r.Status} {r.Detail}");
        var ok = results.Count(r => r.Success);
        Log($"{(ok == results.Count ? "✔" : "✖")} Issue TAP: {ok} of {results.Count} succeeded.");
        foreach (var row in rows) row.Selected = false;
        UpdateFrameTitles();
        Dialogs.TapResults(_app, results);
        RefreshTap(quiet: true);
    }

    private void DeleteTap()
    {
        var rows = Targets(_tapTable, _tapRows, r => r.Selected).Where(r => r.Tap is not null).ToList();
        if (rows.Count == 0) { Log("Check users that have a TAP, then F3."); return; }
        var names = string.Join("\n", rows.Take(10).Select(r => $"• {r.User.UserPrincipalName}"));
        if (!Dialogs.Confirm(_app, "Delete TAPs", $"Delete the TAP of {rows.Count} user(s)?\n\n{names}", "_Delete")) return;
        var results = RunAction($"Deleting {rows.Count} TAP(s)…", ct => _ctx.Tap.DeleteAsync(rows.Select(r => r.User).ToList(), ct));
        if (results is null) return;
        LogResults("Delete TAP", results);
        if (results.Any(r => !r.Success)) Dialogs.Results(_app, "Delete results", results);
        RefreshTap(quiet: true);
    }

    private void AddUsers()
    {
        var picked = Dialogs.AddUsers(_app, _ctx.Tap, Log);
        Track(picked);
    }

    private void Track(IReadOnlyList<TrackedUser> users)
    {
        var added = _ctx.State.Track(users);
        if (added.Count == 0) { if (users.Count > 0) Log("Those users are already tracked."); return; }
        SaveState();
        Log($"Now tracking {string.Join(", ", added.Take(5).Select(u => u.UserPrincipalName))}{(added.Count > 5 ? $" and {added.Count - 5} more" : "")}." +
            " Save to config (F9) to keep them in the config file.");
        RefreshTap(quiet: true);
    }

    private void RemoveUsers()
    {
        var rows = Targets(_tapTable, _tapRows, r => r.Selected);
        if (rows.Count == 0) { Log("Check users to stop tracking, then Untrack (F7)."); return; }
        if (!Dialogs.Confirm(_app, "Stop tracking", $"Stop tracking {rows.Count} user(s)? Their TAPs are not changed.", "_Untrack")) return;
        var ids = rows.Select(r => r.User.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _ctx.State.TrackedTapUsers.RemoveAll(u => ids.Contains(u.Id));
        SaveState();
        _tapRows = _tapRows.Where(r => !ids.Contains(r.User.Id)).ToList();
        SetTapSource();
        UpdateFrameTitles();
        Log($"Stopped tracking {rows.Count} user(s).");
        var upns = rows.Select(r => r.User.UserPrincipalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_ctx.Config.TapUsers.Any(u => upns.Contains(u.UserPrincipalName) || ids.Contains(u.Id)))
            Log("Some of them are listed in the config's tap.users and return at the next start; Save to config (F9) to update it.");
    }

    private void SaveUsersToConfig()
    {
        var users = _ctx.State.TrackedTapUsers.ToList();
        // Demo users never go into the real config; without a config file, save to the user config in the home folder.
        var defaultPath = !_ctx.Demo && _ctx.Config.SourcePath is { } source
            ? source
            : Path.Combine(AppState.Directory, _ctx.Demo ? "accessdeck.demo.json" : AppConfig.FileName);
        var path = Dialogs.SaveTrackedUsers(_app, users.Count, defaultPath);
        if (path is null) return;
        try
        {
            var full = Path.GetFullPath(path);
            AppConfig.SaveTapUsers(full, users, _ctx.Config.TenantId);
            if (string.Equals(full, _ctx.Config.SourcePath, StringComparison.OrdinalIgnoreCase))
            {
                _ctx.Config.TapUsers.Clear();
                _ctx.Config.TapUsers.AddRange(users);
            }
            Log($"✔ Saved {users.Count} tracked user(s) to tap.users in {full}.");
        }
        catch (Exception ex)
        {
            Log($"✖ Could not save tracked users to {path}: {ex.Message}");
            MessageBox.ErrorQuery(_app, "Save failed", ex.Message, "_OK");
        }
    }

    private void DiscoverUsers()
    {
        Log("Discovering users with a registered TAP (authentication methods report; may lag a few hours)…");
        var outcome = RunAction("Discovering users with a TAP…", async ct =>
        {
            var (users, error) = await _ctx.Tap.DiscoverAsync(ct);
            return new Tuple<IReadOnlyList<TrackedUser>, string?>(users, error);
        });
        if (outcome is null) return;
        if (outcome.Item2 is { } discoveryError) { Log($"✖ Discovery failed: {discoveryError}"); return; }
        Log($"Discovery found {outcome.Item1.Count} user(s) with a TAP registered.");
        Track(outcome.Item1);
    }

    private void SaveState()
    {
        try { _ctx.State.Save(_ctx.StateKey); }
        catch (Exception ex) { Log($"⚠ Could not save tracked users and apps: {ex.Message}"); }
    }

    #endregion

    #region App consent actions

    private void RefreshConsent(bool quiet = false)
    {
        _consentLoaded = true;
        var apps = _ctx.State.TrackedApps.ToList();
        RunBackground("Loading consent…", async ct =>
        {
            var rows = await _ctx.Consent.LoadAsync(apps, ct);
            Ui(() =>
            {
                static string Key(ConsentRow r) => $"{r.App.AppId}|{r.Api?.Id}|{r.Kind}|{r.Permission}";
                var checkedKeys = _consentRows.Where(r => r.Selected).Select(Key).ToHashSet();
                foreach (var r in rows) r.Selected = checkedKeys.Contains(Key(r));
                // Stable sort: rows of one app keep the backend's API / type / permission order.
                _consentRows = rows.OrderBy(r => r.App.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
                _consentRefreshed = DateTimeOffset.Now;
                SetConsentSources();
                UpdateHeader();
                if (!quiet)
                    Log($"App consent: {apps.Count} tracked app(s), {rows.Count(r => r.Permission is not null)} admin-consented permission(s)." +
                        (apps.Count == 0 ? " Use Add apps (F4)." : ""));
                var errors = rows.Where(r => r.Error is not null).ToList();
                if (errors.Count > 0) Log($"⚠ Consent unavailable for {errors.Count} app(s): {errors[0].Error}");
            });
        });
    }

    private void GrantConsent()
    {
        if (SelectedApp is not { } selected) { Log("Add an app with Add apps (F4), select it (Space), then F2."); return; }
        if (selected.ClientId is not { } clientId) { Log($"⚠ Cannot grant to {selected.App.DisplayName}: {selected.Error}"); return; }
        var client = new ServicePrincipal(clientId, selected.App.AppId, selected.App.DisplayName);
        if (Dialogs.GrantPermissions(_app, _ctx.Consent, client, _consentRows, Log) is not { } picked) return;
        var (api, permissions) = picked;

        var lines = new List<string>();
        foreach (var kind in new[] { PermissionKind.Delegated, PermissionKind.Application })
        {
            var values = permissions.Where(p => p.Kind == kind).Select(p => p.Value).ToList();
            if (values.Count > 0) lines.Add($"{kind}: {string.Join(", ", values)}");
        }
        lines.Add(permissions.Any(p => p.Kind == PermissionKind.Application)
            ? "\nApplication permissions let the app act without a signed-in user. Microsoft Graph ones need Privileged Role Administrator."
            : "\nDelegated permissions are consented for all users of the app.");
        if (!Dialogs.Confirm(_app, "Grant admin consent", $"Grant {api.Api.DisplayName} permissions to {client.DisplayName}?\n\n{string.Join("\n", lines)}", "_Grant")) return;

        var results = RunAction($"Granting {permissions.Count} permission(s)…", ct => _ctx.Consent.GrantAsync([client], api, permissions, ct));
        if (results is null) return;
        LogResults("Grant consent", results);
        if (results.Any(r => !r.Success)) Dialogs.Results(_app, "Grant results", results);
        RefreshConsent(quiet: true);
    }

    private void RevokeConsent()
    {
        var rows = Targets(_grantsTable, _grantRows, r => r.Selected);
        if (rows.Count == 0) { Log("Check the permissions to revoke (Space), then F3."); return; }
        var names = string.Join("\n", rows.Take(10).Select(r => $"• {r.Api?.DisplayName} · {r.Permission} ({r.Kind})"));
        if (rows.Count > 10) names += $"\n… and {rows.Count - 10} more";
        // AccessDeck signs in with this app, so revoking its delegated scopes can lock this tab (and Graph PowerShell) out.
        var self = rows.Any(r => r.App.AppId == TokenProvider.GraphClientId && r.Kind == PermissionKind.Delegated)
            ? "\n\nAccessDeck and Microsoft Graph PowerShell sign in with Microsoft Graph Command Line Tools: they lose these permissions for every user."
            : "";
        if (!Dialogs.Confirm(_app, "Revoke admin consent", $"Revoke {rows.Count} permission(s) of {rows[0].App.DisplayName}?\n\n{names}{self}", "_Revoke")) return;

        var results = RunAction($"Revoking {rows.Count} permission(s)…", ct => _ctx.Consent.RevokeAsync(rows, ct));
        if (results is null) return;
        LogResults("Revoke consent", results);
        if (results.Any(r => !r.Success)) Dialogs.Results(_app, "Revoke results", results);
        ClearConsentChecks();
        RefreshConsent(quiet: true);
    }

    private void AddApps()
    {
        var picked = Dialogs.AddApps(_app, _ctx.Consent, Log);
        var tracked = _ctx.State.TrackedApps;
        var added = picked.DistinctBy(p => p.AppId)
            .Where(p => !tracked.Any(t => string.Equals(t.AppId, p.AppId, StringComparison.OrdinalIgnoreCase)))
            .Select(p => new TrackedApp(p.AppId, p.DisplayName)).ToList();
        if (added.Count == 0) { if (picked.Count > 0) Log("Those apps are already tracked."); return; }
        tracked.AddRange(added);
        SaveState();
        Log($"Now tracking {string.Join(", ", added.Take(5).Select(a => a.DisplayName))}{(added.Count > 5 ? $" and {added.Count - 5} more" : "")}.");
        RefreshConsent(quiet: true);
    }

    private void UntrackApp()
    {
        if (SelectedApp is not { } selected) { Log("Select an app to stop tracking (Space), then Untrack (F7)."); return; }
        if (!Dialogs.Confirm(_app, "Stop tracking", $"Stop tracking {selected.App.DisplayName}? Its permissions are not changed.", "_Untrack")) return;
        _ctx.State.TrackedApps.RemoveAll(a => string.Equals(a.AppId, selected.App.AppId, StringComparison.OrdinalIgnoreCase));
        SaveState();
        _consentRows = _consentRows.Except(selected.Rows).ToList();
        SetConsentSources();
        Log($"Stopped tracking {selected.App.DisplayName}.");
    }

    private void ClearConsentChecks()
    {
        foreach (var r in _consentRows) r.Selected = false;
        _grantsTable.SetNeedsDraw();
        UpdateFrameTitles();
    }

    #endregion
}
