using AccessDeck.Config;
using AccessDeck.Pim;
using AccessDeck.Tap;

namespace AccessDeck.Demo;

/// <summary>In-memory backends for --demo (UI walkthrough without a tenant) and smoke tests.</summary>
public sealed class DemoPimBackend : IPimBackend
{
    private readonly Lock _lock = new();
    private readonly List<(EligibleRole Role, RolePolicy Policy)> _eligible;
    private readonly List<ActiveRole> _active = [];

    public TimeSpan Latency { get; init; } = TimeSpan.FromMilliseconds(400);
    /// <summary>Delay for reading role policies (slow on real tenants with many Azure scopes).</summary>
    public TimeSpan? PolicyLatency { get; init; }

    public DemoPimBackend()
    {
        static EligibleRole Entra(string name, bool fav) => new()
        {
            Kind = RoleKind.Entra, RoleName = name, RoleDefinitionId = Guid.NewGuid().ToString(), Scope = "/",
            ScopeDisplay = "Tenant", MemberType = "Direct", Favorite = fav,
        };
        static EligibleRole Azure(string name, string scope, string display, bool fav) => new()
        {
            Kind = RoleKind.Azure, RoleName = name, RoleDefinitionId = $"{scope}/providers/Microsoft.Authorization/roleDefinitions/{Guid.NewGuid()}",
            Scope = scope, ScopeDisplay = display, MemberType = "Direct", Favorite = fav, EligibilityScheduleId = Guid.NewGuid().ToString(),
        };
        var sub = "/subscriptions/00000000-0000-0000-0000-000000000001";
        _eligible =
        [
            (Entra("Authentication Administrator", true), new RolePolicy { MaxDuration = TimeSpan.FromHours(8), RequiresJustification = true, RequiresMfa = true }),
            (Entra("User Administrator", true), new RolePolicy { MaxDuration = TimeSpan.FromHours(8), RequiresJustification = true }),
            (Entra("Application Administrator", true), new RolePolicy { MaxDuration = TimeSpan.FromHours(4), RequiresJustification = true }),
            (Entra("Global Reader", false), new RolePolicy { MaxDuration = TimeSpan.FromHours(10) }),
            (Entra("Privileged Role Administrator", false), new RolePolicy { MaxDuration = TimeSpan.FromHours(2), RequiresApproval = true, RequiresJustification = true }),
            (Azure("Owner", sub, "Contoso-Dev (sub)", true), new RolePolicy { MaxDuration = TimeSpan.FromHours(8), RequiresJustification = true }),
            (Azure("Contributor", $"{sub}/resourceGroups/rg-web", "rg-web (RG)", false), new RolePolicy { MaxDuration = TimeSpan.FromHours(8), RequiresTicket = true }),
        ];
        var ur = _eligible[1].Role;
        _active.Add(new ActiveRole
        {
            Kind = ur.Kind, RoleName = ur.RoleName, RoleDefinitionId = ur.RoleDefinitionId, Scope = ur.Scope, ScopeDisplay = ur.ScopeDisplay,
            MemberType = "Direct", AssignmentType = "Activated", Start = DateTimeOffset.UtcNow.AddHours(-1), End = DateTimeOffset.UtcNow.AddHours(3).AddMinutes(12),
        });
        _active.Add(new ActiveRole
        {
            Kind = RoleKind.Entra, RoleName = "Directory Readers", RoleDefinitionId = Guid.NewGuid().ToString(), Scope = "/", ScopeDisplay = "Tenant",
            MemberType = "Group", AssignmentType = "Assigned", Start = DateTimeOffset.UtcNow.AddDays(-90),
        });
    }

    public async Task<PimSnapshot> LoadAsync(CancellationToken ct)
    {
        await Task.Delay(Latency, ct);
        var snap = new PimSnapshot();
        lock (_lock)
        {
            _active.RemoveAll(a => a.End is { } end && end <= DateTimeOffset.UtcNow);
            snap.Active.AddRange(_active.OrderBy(a => a.Kind).ThenByDescending(a => a.IsActivated).ThenBy(a => a.RoleName));
            foreach (var (role, _) in _eligible.OrderBy(e => e.Role.Kind).ThenByDescending(e => e.Role.Favorite).ThenBy(e => e.Role.RoleName))
            {
                snap.Eligible.Add(new EligibleRole
                {
                    Kind = role.Kind, RoleName = role.RoleName, RoleDefinitionId = role.RoleDefinitionId, Scope = role.Scope,
                    ScopeDisplay = role.ScopeDisplay, MemberType = role.MemberType, Favorite = role.Favorite,
                    EligibilityScheduleId = role.EligibilityScheduleId,
                    ActiveAssignment = _active.FirstOrDefault(a => a.Key == role.Key),
                });
            }
        }
        snap.Warnings.Add("Demo mode: no tenant calls are made.");
        return snap;
    }

    public async Task LoadPoliciesAsync(IReadOnlyList<EligibleRole> roles, CancellationToken ct)
    {
        if (roles.Any(r => r.Policy is null)) await Task.Delay(PolicyLatency ?? Latency, ct);
        foreach (var r in roles) r.Policy ??= _eligible.First(e => e.Role.Key == r.Key).Policy;
    }

    public async Task<IReadOnlyList<ActionResult>> ActivateAsync(IReadOnlyList<EligibleRole> roles, ActivationRequest request, CancellationToken ct)
    {
        await LoadPoliciesAsync(roles, ct);
        await Task.Delay(Latency, ct);
        var results = new List<ActionResult>();
        lock (_lock)
        {
            foreach (var r in roles)
            {
                if (_active.Any(a => a.Key == r.Key)) { results.Add(new(r.Label, true, "AlreadyActive", "Role is already active")); continue; }
                if (r.Policy!.RequiresApproval) { results.Add(new(r.Label, true, "PendingApproval", "Request submitted; waiting for approval")); continue; }
                if (r.Policy.RequiresTicket && string.IsNullOrWhiteSpace(request.TicketNumber))
                {
                    results.Add(new(r.Label, false, "Failed", "RoleAssignmentRequestPolicyValidationFailed: TicketingRule. Policy requires ticket information."));
                    continue;
                }
                var duration = r.Policy.MaxDuration is { } max && request.Duration > max ? max : request.Duration;
                _active.Add(new ActiveRole
                {
                    Kind = r.Kind, RoleName = r.RoleName, RoleDefinitionId = r.RoleDefinitionId, Scope = r.Scope, ScopeDisplay = r.ScopeDisplay,
                    MemberType = "Direct", AssignmentType = "Activated", Start = DateTimeOffset.UtcNow, End = DateTimeOffset.UtcNow + duration,
                });
                results.Add(new(r.Label, true, "Provisioned", $"Activated for {Format.Duration(duration)}{(duration < request.Duration ? " (clamped to policy maximum)" : "")}"));
            }
        }
        return results;
    }

    public async Task<IReadOnlyList<ActionResult>> DeactivateAsync(IReadOnlyList<ActiveRole> roles, CancellationToken ct)
    {
        await Task.Delay(Latency, ct);
        lock (_lock)
        {
            return roles.Select(r =>
            {
                if (!r.IsActivated) return new ActionResult(r.Label, false, "Skipped", "Permanent assignment; only PIM activations can be deactivated.");
                _active.RemoveAll(a => a.Key == r.Key && a.IsActivated);
                return new ActionResult(r.Label, true, "Revoked", "Deactivated");
            }).ToList();
        }
    }
}

public sealed class DemoTapBackend : ITapBackend
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TapInfo> _taps = [];
    private readonly List<TrackedUser> _directory =
    [
        new("11111111-0000-0000-0000-000000000001", "adele.vance@contoso.com", "Adele Vance"),
        new("11111111-0000-0000-0000-000000000002", "alex.wilber@contoso.com", "Alex Wilber"),
        new("11111111-0000-0000-0000-000000000003", "diego.siciliani@contoso.com", "Diego Siciliani"),
        new("11111111-0000-0000-0000-000000000004", "grady.archie@contoso.com", "Grady Archie"),
        new("11111111-0000-0000-0000-000000000005", "isaiah.langer@contoso.com", "Isaiah Langer"),
        new("11111111-0000-0000-0000-000000000006", "lee.gu@contoso.com", "Lee Gu"),
        new("11111111-0000-0000-0000-000000000007", "megan.bowen@contoso.com", "Megan Bowen"),
    ];

    public TimeSpan Latency { get; init; } = TimeSpan.FromMilliseconds(400);

    public DemoTapBackend()
    {
        var now = DateTimeOffset.UtcNow;
        _taps[_directory[0].Id] = new TapInfo("t1", now.AddHours(-2), now.AddHours(-2), 480, false, true, "EnabledByPolicy");
        _taps[_directory[1].Id] = new TapInfo("t2", now.AddDays(-3), now.AddDays(-3), 60, false, false, "Expired");
        _taps[_directory[2].Id] = new TapInfo("t3", now.AddMinutes(-5), now.AddHours(20), 120, true, false, "NotYetValid");
        _taps[_directory[3].Id] = new TapInfo("t4", now.AddMinutes(-50), now.AddMinutes(-50), 60, false, true, "EnabledByPolicy");
    }

    /// <summary>Initial tracked users for a fresh demo state.</summary>
    public IReadOnlyList<TrackedUser> SeedUsers => _directory.Take(5).ToList();

    public async Task<IReadOnlyList<TapUserRow>> LoadAsync(IReadOnlyList<TrackedUser> users, CancellationToken ct)
    {
        await Task.Delay(Latency, ct);
        lock (_lock) return users.Select(u => new TapUserRow { User = u, Tap = _taps.GetValueOrDefault(u.Id) }).ToList();
    }

    public async Task<IReadOnlyList<TrackedUser>> SearchUsersAsync(string query, CancellationToken ct)
    {
        await Task.Delay(Latency, ct);
        return _directory.Where(u => u.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                                     || u.UserPrincipalName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public async Task<(IReadOnlyList<TrackedUser> Users, string? Error)> DiscoverAsync(CancellationToken ct)
    {
        await Task.Delay(Latency, ct);
        lock (_lock) return (_directory.Where(u => _taps.ContainsKey(u.Id)).ToList(), null);
    }

    public async Task<IReadOnlyList<TapIssueResult>> IssueAsync(IReadOnlyList<TrackedUser> users, TapRequest request, CancellationToken ct)
    {
        await Task.Delay(Latency, ct);
        lock (_lock)
        {
            return users.Select(u =>
            {
                var replaced = _taps.Remove(u.Id);
                var now = DateTimeOffset.UtcNow;
                var start = request.Start ?? now;
                var tap = new TapInfo(Guid.NewGuid().ToString(), now, start, request.LifetimeMinutes, request.UsableOnce, start <= now,
                    start <= now ? "EnabledByPolicy" : "NotYetValid");
                _taps[u.Id] = tap;
                return new TapIssueResult(u, true, "Created", replaced ? "Replaced 1 TAP" : "", RandomCode(), tap);
            }).ToList();
        }
    }

    public async Task<IReadOnlyList<ActionResult>> DeleteAsync(IReadOnlyList<TrackedUser> users, CancellationToken ct)
    {
        await Task.Delay(Latency, ct);
        lock (_lock)
        {
            return users.Select(u => _taps.Remove(u.Id)
                ? new ActionResult(u.UserPrincipalName, true, "Deleted", "Deleted 1 TAP")
                : new ActionResult(u.UserPrincipalName, true, "NoTap", "User had no TAP")).ToList();
        }
    }

    private static string RandomCode()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789+-*!";
        return string.Create(12, 0, (span, _) => { for (var i = 0; i < span.Length; i++) span[i] = chars[Random.Shared.Next(chars.Length)]; });
    }
}
