using AccessDeck.Config;
using AccessDeck.Pim;

namespace AccessDeck.Consent;

public enum PermissionKind { Delegated, Application }

/// <summary>A service principal: an enterprise app (the client) or an API (the resource).</summary>
public sealed record ServicePrincipal(string Id, string AppId, string DisplayName, string? OwnerTenantId = null);

/// <summary>A delegated scope or an application role exposed by an API.</summary>
public sealed record ApiPermission(string Id, string Value, PermissionKind Kind, string Description);

public sealed record ApiCatalog(ServicePrincipal Api, IReadOnlyList<ApiPermission> Permissions);

/// <summary>
/// One tenant-wide permission of a tracked app. <see cref="Permission"/> is null for an app without admin consent
/// (or when <see cref="Error"/> is set), so every tracked app has at least one row.
/// </summary>
public sealed class ConsentRow
{
    public required TrackedApp App { get; init; }
    /// <summary>Object id of the app's service principal.</summary>
    public string? ClientId { get; init; }
    public ServicePrincipal? Api { get; init; }
    public PermissionKind Kind { get; init; }
    public string? Permission { get; init; }
    /// <summary>oauth2PermissionGrant id (delegated) or appRoleAssignment id (application).</summary>
    public string? GrantId { get; init; }
    public string? Error { get; init; }
    public bool Selected { get; set; }
}

public interface IConsentBackend
{
    Task<IReadOnlyList<ConsentRow>> LoadAsync(IReadOnlyList<TrackedApp> apps, CancellationToken ct);
    /// <summary>Enterprise apps by display name words, app id or object id; <paramref name="tenantOnly"/> keeps apps registered in this tenant.</summary>
    Task<IReadOnlyList<ServicePrincipal>> SearchAsync(string query, bool tenantOnly, CancellationToken ct);
    Task<ApiCatalog> GetCatalogAsync(string apiAppId, CancellationToken ct);
    Task<IReadOnlyList<ActionResult>> GrantAsync(IReadOnlyList<ServicePrincipal> apps, ApiCatalog api, IReadOnlyList<ApiPermission> permissions, CancellationToken ct);
    Task<IReadOnlyList<ActionResult>> RevokeAsync(IReadOnlyList<ConsentRow> rows, CancellationToken ct);
}
