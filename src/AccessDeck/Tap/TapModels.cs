using AccessDeck.Config;
using AccessDeck.Pim;

namespace AccessDeck.Tap;

public enum TapState { None, Active, NotYetValid, Expired, Used, Unknown }

public sealed record TapInfo(
    string Id,
    DateTimeOffset? Created,
    DateTimeOffset? Start,
    int? LifetimeMinutes,
    bool UsableOnce,
    bool? IsUsable,
    string? UsabilityReason)
{
    public DateTimeOffset? End => (Start ?? Created) is { } s && LifetimeMinutes is { } m ? s.AddMinutes(m) : null;

    public TapState StateAt(DateTimeOffset now)
    {
        switch (UsabilityReason)
        {
            case "Expired": return TapState.Expired;
            case "OneTimeUsed": return TapState.Used;
            case "NotYetValid": return TapState.NotYetValid;
        }
        if (End is { } end && end <= now) return TapState.Expired;
        if (Start is { } start && start > now) return TapState.NotYetValid;
        if (IsUsable == true || UsabilityReason == "EnabledByPolicy") return TapState.Active;
        return IsUsable == false ? TapState.Unknown : TapState.Active;
    }

    /// <summary>A TAP that can never be used again is safe to replace without confirmation.</summary>
    public bool IsStale(DateTimeOffset now) => StateAt(now) is TapState.Expired or TapState.Used;
}

public sealed class TapUserRow
{
    public required TrackedUser User { get; init; }
    public TapInfo? Tap { get; set; }
    public string? Error { get; set; }
    public bool Selected { get; set; }

    public TapState StateAt(DateTimeOffset now) => Error is not null ? TapState.Unknown : Tap?.StateAt(now) ?? TapState.None;
}

public sealed record TapRequest(DateTimeOffset? Start, int LifetimeMinutes, bool UsableOnce)
{
    public const int MinMinutes = 10;
    public const int MaxMinutes = 43200;
}

public sealed record TapIssueResult(TrackedUser User, bool Success, string Status, string Detail, string? Code, TapInfo? Tap);

public interface ITapBackend
{
    Task<IReadOnlyList<TapUserRow>> LoadAsync(IReadOnlyList<TrackedUser> users, CancellationToken ct);
    Task<IReadOnlyList<TrackedUser>> SearchUsersAsync(string query, CancellationToken ct);
    /// <summary>Users that have a TAP registered (tenant report; needs AuditLog.Read.All).</summary>
    Task<(IReadOnlyList<TrackedUser> Users, string? Error)> DiscoverAsync(CancellationToken ct);
    Task<IReadOnlyList<TapIssueResult>> IssueAsync(IReadOnlyList<TrackedUser> users, TapRequest request, CancellationToken ct);
    Task<IReadOnlyList<ActionResult>> DeleteAsync(IReadOnlyList<TrackedUser> users, CancellationToken ct);
}
