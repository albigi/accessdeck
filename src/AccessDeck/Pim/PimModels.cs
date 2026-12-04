namespace AccessDeck.Pim;

public enum RoleKind { Entra, Azure }

public sealed class RolePolicy
{
    public TimeSpan? MaxDuration { get; init; }
    public bool RequiresJustification { get; init; }
    public bool RequiresTicket { get; init; }
    public bool RequiresMfa { get; init; }
    public bool RequiresApproval { get; init; }
    public string? AuthenticationContext { get; init; }
    public string? Error { get; init; }

    public string Summary
    {
        get
        {
            if (Error is not null) return "?";
            var parts = new List<string>();
            if (MaxDuration is { } max) parts.Add($"max {Format.Duration(max)}");
            if (RequiresApproval) parts.Add("approval");
            if (RequiresMfa) parts.Add("MFA");
            if (AuthenticationContext is not null) parts.Add("auth ctx");
            if (RequiresTicket) parts.Add("ticket");
            if (RequiresJustification) parts.Add("justif.");
            return string.Join(", ", parts);
        }
    }
}

public abstract class RoleBase
{
    public required RoleKind Kind { get; init; }
    public required string RoleName { get; init; }
    /// <summary>Entra: role definition GUID. Azure: full role definition resource ID.</summary>
    public required string RoleDefinitionId { get; init; }
    /// <summary>Entra: directoryScopeId ("/" = tenant). Azure: ARM scope.</summary>
    public required string Scope { get; init; }
    public required string ScopeDisplay { get; init; }
    public string? MemberType { get; init; }
    public DateTimeOffset? Start { get; init; }
    public DateTimeOffset? End { get; init; }
    public bool Selected { get; set; }

    public string Key => $"{Kind}|{RoleDefinitionId.Split('/')[^1]}|{Scope.TrimEnd('/')}".ToLowerInvariant();
    /// <summary>"Directory" (Entra ID role) or "Azure" (Azure resource role).</summary>
    public string KindLabel => Kind == RoleKind.Entra ? "Directory" : "Azure";
    public string Label => $"{KindLabel} role '{RoleName}' ({ScopeDisplay})";
}

public sealed class EligibleRole : RoleBase
{
    /// <summary>Azure only: eligibility schedule to link the activation request to.</summary>
    public string? EligibilityScheduleId { get; init; }
    public bool Favorite { get; set; }
    public RolePolicy? Policy { get; set; }
    public ActiveRole? ActiveAssignment { get; set; }
}

public sealed class ActiveRole : RoleBase
{
    /// <summary>"Activated" (PIM, time-bound) or "Assigned" (permanent / direct).</summary>
    public required string AssignmentType { get; init; }
    public bool IsActivated => string.Equals(AssignmentType, "Activated", StringComparison.OrdinalIgnoreCase);
}

public sealed class PimSnapshot
{
    public List<EligibleRole> Eligible { get; } = [];
    public List<ActiveRole> Active { get; } = [];
    public List<string> Warnings { get; } = [];
}

public sealed record ActivationRequest(string Justification, TimeSpan Duration, string? TicketNumber, string? TicketSystem);

public sealed record ActionResult(string Target, bool Success, string Status, string Detail);

public interface IPimBackend
{
    Task<PimSnapshot> LoadAsync(CancellationToken ct);
    Task LoadPoliciesAsync(IReadOnlyList<EligibleRole> roles, CancellationToken ct);
    Task<IReadOnlyList<ActionResult>> ActivateAsync(IReadOnlyList<EligibleRole> roles, ActivationRequest request, CancellationToken ct);
    Task<IReadOnlyList<ActionResult>> DeactivateAsync(IReadOnlyList<ActiveRole> roles, CancellationToken ct);
}
