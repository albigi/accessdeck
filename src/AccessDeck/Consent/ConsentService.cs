using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AccessDeck.Auth;
using AccessDeck.Config;
using AccessDeck.Http;
using AccessDeck.Pim;

namespace AccessDeck.Consent;

/// <summary>
/// Tenant-wide admin consent via Microsoft Graph: delegated permissions are oauth2PermissionGrants with consentType
/// AllPrincipals, application permissions are appRoleAssignments. Never creates service principals.
/// </summary>
public sealed partial class ConsentService(RestClient rest) : IConsentBackend
{
    private const string SpSelect = "$select=id,appId,displayName,appOwnerOrganizationId";
    private static readonly string[] Scopes = TokenProvider.ConsentScopes;
    // Tasks, so apps loading in parallel share one fetch of the same API's catalog.
    private readonly ConcurrentDictionary<string, Task<ApiCatalog>> _catalogs = new();
    private string? _tenantId;

    public async Task<IReadOnlyList<ConsentRow>> LoadAsync(IReadOnlyList<TrackedApp> apps, CancellationToken ct)
        => (await Task.WhenAll(apps.Select(a => LoadAppAsync(a, ct)))).SelectMany(r => r).ToList();

    private async Task<IReadOnlyList<ConsentRow>> LoadAppAsync(TrackedApp app, CancellationToken ct)
    {
        var sp = await rest.GetAsync(Api.Graph, $"{ByAppId(app.AppId)}?{SpSelect}", Scopes, ct);
        if (!sp.Ok)
            return [new ConsentRow { App = app, Error = sp.StatusCode == 404 ? "No enterprise app (service principal) for this app ID in the tenant." : Error(sp) }];
        var clientId = sp.Body.Str("id")!;
        app = app with { DisplayName = sp.Body.Str("displayName") ?? app.DisplayName };

        var grantsTask = rest.GetAllAsync(Api.Graph,
            $"/v1.0/oauth2PermissionGrants?$filter={Uri.EscapeDataString($"clientId eq '{clientId}' and consentType eq 'AllPrincipals'")}", Scopes, ct);
        var rolesTask = rest.GetAllAsync(Api.Graph, $"/v1.0/servicePrincipals/{clientId}/appRoleAssignments", Scopes, ct);
        var (grants, roles) = (await grantsTask, await rolesTask);
        if (!grants.Ok || !roles.Ok) return [new ConsentRow { App = app, ClientId = clientId, Error = Error(grants.Ok ? roles : grants) }];

        var rows = new List<ConsentRow>();
        foreach (var g in grants.Body.Items())
        {
            var api = (await TryCatalogAsync(g.Str("resourceId")!, null, ct)).Api;
            rows.AddRange((g.Str("scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => new ConsentRow
            {
                App = app, ClientId = clientId, Api = api, Kind = PermissionKind.Delegated, Permission = s, GrantId = g.Str("id"),
            }));
        }
        foreach (var a in roles.Body.Items())
        {
            var roleId = a.Str("appRoleId");
            var catalog = await TryCatalogAsync(a.Str("resourceId")!, a.Str("resourceDisplayName"), ct);
            var value = catalog.Permissions.FirstOrDefault(p => p.Kind == PermissionKind.Application && p.Id == roleId)?.Value
                        ?? (roleId == Guid.Empty.ToString() ? "(default access)" : roleId);
            rows.Add(new ConsentRow { App = app, ClientId = clientId, Api = catalog.Api, Kind = PermissionKind.Application, Permission = value, GrantId = a.Str("id") });
        }
        if (rows.Count == 0) rows.Add(new ConsentRow { App = app, ClientId = clientId });
        return rows.OrderBy(r => r.Api?.DisplayName).ThenBy(r => r.Kind).ThenBy(r => r.Permission, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<ServicePrincipal>> SearchAsync(string query, bool tenantOnly, CancellationToken ct)
    {
        query = query.Trim();
        var tenant = tenantOnly ? await TenantIdAsync(ct) : null;
        if (Guid.TryParse(query, out var guid))
        {
            // An app id first, then a service principal object id.
            foreach (var uri in new[] { ByAppId(guid.ToString()), $"/v1.0/servicePrincipals/{guid}" })
            {
                var r = await rest.GetAsync(Api.Graph, $"{uri}?{SpSelect}", Scopes, ct);
                if (r.Ok) return new[] { ParseSp(r.Body!) }.Where(s => tenant is null || string.Equals(s.OwnerTenantId, tenant, StringComparison.OrdinalIgnoreCase)).ToList();
                if (r.StatusCode != 404) throw new InvalidOperationException(Error(r));
            }
            return [];
        }

        var words = query.Replace("\"", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 && tenant is null) return [];
        // $search and the appOwnerOrganizationId filter are advanced queries: $count=true makes RestClient send ConsistencyLevel.
        var uriQuery = $"{SpSelect}&$count=true&$top=50";
        if (words.Length > 0) uriQuery += "&$search=" + Uri.EscapeDataString(string.Join(" AND ", words.Select(w => $"\"displayName:{w}\"")));
        if (tenant is not null) uriQuery += "&$filter=" + Uri.EscapeDataString($"appOwnerOrganizationId eq {tenant}");
        var resp = await rest.GetAsync(Api.Graph, $"/v1.0/servicePrincipals?{uriQuery}", Scopes, ct);
        if (!resp.Ok) throw new InvalidOperationException(Error(resp));
        return resp.Body.Items("value").Select(ParseSp).OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<ApiCatalog> GetCatalogAsync(string apiAppId, CancellationToken ct)
    {
        var catalog = await FetchCatalogAsync(ByAppId(apiAppId), ct);
        _catalogs[catalog.Api.Id] = Task.FromResult(catalog);
        return catalog;
    }

    public async Task<IReadOnlyList<ActionResult>> GrantAsync(IReadOnlyList<ServicePrincipal> apps, ApiCatalog api, IReadOnlyList<ApiPermission> permissions, CancellationToken ct)
    {
        var scopes = permissions.Where(p => p.Kind == PermissionKind.Delegated).Select(p => p.Value).ToList();
        var roles = permissions.Where(p => p.Kind == PermissionKind.Application).ToList();
        var results = await Task.WhenAll(apps.Select(async app =>
        {
            var list = new List<ActionResult>();
            if (scopes.Count > 0) list.Add(await GrantScopesAsync(app, api.Api, scopes, ct));
            if (roles.Count > 0) list.AddRange(await GrantRolesAsync(app, api.Api, roles, ct));
            return list;
        }));
        return results.SelectMany(r => r).ToList();
    }

    private async Task<ActionResult> GrantScopesAsync(ServicePrincipal app, ServicePrincipal api, IReadOnlyList<string> scopes, CancellationToken ct)
    {
        var target = $"{app.DisplayName} · {api.DisplayName}";
        var filter = $"clientId eq '{app.Id}' and consentType eq 'AllPrincipals' and resourceId eq '{api.Id}'";
        var grants = await rest.GetAllAsync(Api.Graph, $"/v1.0/oauth2PermissionGrants?$filter={Uri.EscapeDataString(filter)}", Scopes, ct);
        if (!grants.Ok) return new ActionResult(target, false, "Failed", Error(grants));
        var existing = grants.Body.Items().FirstOrDefault();
        var current = (existing.Str("scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var added = scopes.Except(current, StringComparer.OrdinalIgnoreCase).ToList();
        if (added.Count == 0) return new ActionResult(target, true, "AlreadyGranted", $"Already granted: {string.Join(' ', scopes)}");

        var resp = existing is null
            ? await rest.SendAsync(Api.Graph, HttpMethod.Post, "/v1.0/oauth2PermissionGrants",
                new { clientId = app.Id, consentType = "AllPrincipals", resourceId = api.Id, scope = string.Join(' ', added) }, Scopes, ct)
            : await rest.SendAsync(Api.Graph, HttpMethod.Patch, $"/v1.0/oauth2PermissionGrants/{existing.Str("id")}",
                new { scope = string.Join(' ', current.Concat(added)) }, Scopes, ct);
        return resp.Ok ? new ActionResult(target, true, "Granted", $"Granted {string.Join(' ', added)}") : new ActionResult(target, false, "Failed", Error(resp));
    }

    private async Task<IReadOnlyList<ActionResult>> GrantRolesAsync(ServicePrincipal app, ServicePrincipal api, IReadOnlyList<ApiPermission> roles, CancellationToken ct)
    {
        var assigned = await rest.GetAllAsync(Api.Graph, $"/v1.0/servicePrincipals/{app.Id}/appRoleAssignments", Scopes, ct);
        if (!assigned.Ok) return [new ActionResult($"{app.DisplayName} · {api.DisplayName}", false, "Failed", Error(assigned))];
        var existing = assigned.Body.Items().Where(a => a.Str("resourceId") == api.Id).Select(a => a.Str("appRoleId")).ToHashSet();
        return await Task.WhenAll(roles.Select(async role =>
        {
            var target = $"{app.DisplayName} · {api.DisplayName} · {role.Value}";
            if (existing.Contains(role.Id)) return new ActionResult(target, true, "AlreadyGranted", "Already granted");
            var resp = await rest.SendAsync(Api.Graph, HttpMethod.Post, $"/v1.0/servicePrincipals/{api.Id}/appRoleAssignedTo",
                new { principalId = app.Id, resourceId = api.Id, appRoleId = role.Id }, Scopes, ct);
            return resp.Ok ? new ActionResult(target, true, "Granted", "Application permission granted") : new ActionResult(target, false, "Failed", Error(resp));
        }));
    }

    public async Task<IReadOnlyList<ActionResult>> RevokeAsync(IReadOnlyList<ConsentRow> rows, CancellationToken ct)
    {
        rows = rows.Where(r => r is { Permission: not null, GrantId: not null }).ToList();
        var delegated = rows.Where(r => r.Kind == PermissionKind.Delegated).GroupBy(r => r.GrantId!).Select(g => RevokeScopesAsync(g.ToList(), ct));
        var application = rows.Where(r => r.Kind == PermissionKind.Application).Select(async r =>
        {
            var resp = await rest.SendAsync(Api.Graph, HttpMethod.Delete, $"/v1.0/servicePrincipals/{r.ClientId}/appRoleAssignments/{r.GrantId}", null, Scopes, ct);
            return resp.Ok || resp.StatusCode == 404
                ? new ActionResult(Label(r), true, "Revoked", "Application permission revoked")
                : new ActionResult(Label(r), false, "Failed", Error(resp));
        });
        return await Task.WhenAll(delegated.Concat(application));
    }

    private async Task<ActionResult> RevokeScopesAsync(IReadOnlyList<ConsentRow> rows, CancellationToken ct)
    {
        var target = $"{rows[0].App.DisplayName} · {rows[0].Api?.DisplayName}";
        var removed = rows.Select(r => r.Permission!).ToList();
        var uri = $"/v1.0/oauth2PermissionGrants/{rows[0].GrantId}";
        // Re-read the grant so scopes granted since the last refresh are kept.
        var grant = await rest.GetAsync(Api.Graph, uri, Scopes, ct);
        if (grant.StatusCode == 404) return new ActionResult(target, true, "Revoked", "Grant no longer exists");
        if (!grant.Ok) return new ActionResult(target, false, "Failed", Error(grant));
        var remaining = (grant.Body.Str("scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => !removed.Contains(s, StringComparer.OrdinalIgnoreCase)).ToList();
        var resp = remaining.Count == 0
            ? await rest.SendAsync(Api.Graph, HttpMethod.Delete, uri, null, Scopes, ct)
            : await rest.SendAsync(Api.Graph, HttpMethod.Patch, uri, new { scope = string.Join(' ', remaining) }, Scopes, ct);
        return resp.Ok || resp.StatusCode == 404
            ? new ActionResult(target, true, "Revoked", $"Revoked {string.Join(' ', removed)}")
            : new ActionResult(target, false, "Failed", Error(resp));
    }

    /// <summary>Catalog of a resource service principal by object id; on failure a stub named after the id so rows still render.</summary>
    private async Task<ApiCatalog> TryCatalogAsync(string id, string? name, CancellationToken ct)
    {
        var task = _catalogs.GetOrAdd(id, _ => FetchCatalogAsync($"/v1.0/servicePrincipals/{id}", CancellationToken.None));
        try { return await task.WaitAsync(ct); }
        catch when (task.IsFaulted || task.IsCanceled)
        {
            _catalogs.TryRemove(new(id, task));
            if (task.Exception?.InnerException is InvalidOperationException) return new ApiCatalog(new ServicePrincipal(id, "", name ?? id), []);
            throw;
        }
    }

    private async Task<ApiCatalog> FetchCatalogAsync(string uri, CancellationToken ct)
    {
        var resp = await rest.GetAsync(Api.Graph, $"{uri}?{SpSelect},oauth2PermissionScopes,appRoles", Scopes, ct);
        if (!resp.Ok) throw new InvalidOperationException(resp.StatusCode == 404 ? "No service principal for this API in the tenant." : Error(resp));
        var body = resp.Body!;
        var delegated = body.Items("oauth2PermissionScopes").Select(p => (p, new ApiPermission(p.Str("id") ?? "", p.Str("value") ?? "", PermissionKind.Delegated, p.Str("adminConsentDisplayName") ?? "")));
        var application = body.Items("appRoles").Where(r => r.Strings("allowedMemberTypes").Contains("Application"))
            .Select(r => (r, new ApiPermission(r.Str("id") ?? "", r.Str("value") ?? "", PermissionKind.Application, r.Str("displayName") ?? "")));
        var permissions = delegated.Concat(application)
            .Where(x => x.Item1.Bool("isEnabled") != false && x.Item2.Value.Length > 0)
            .Select(x => x.Item2)
            .OrderBy(p => p.Value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ApiCatalog(ParseSp(body), permissions);
    }

    private async Task<string> TenantIdAsync(CancellationToken ct)
    {
        if (_tenantId is not null) return _tenantId;
        var resp = await rest.GetAsync(Api.Graph, "/v1.0/organization?$select=id", ct: ct);
        return _tenantId = resp.Body.Items("value").FirstOrDefault().Str("id") ?? throw new InvalidOperationException(Error(resp));
    }

    private static string ByAppId(string appId) => $"/v1.0/servicePrincipals(appId='{Uri.EscapeDataString(appId.Replace("'", "''"))}')";

    private static string Label(ConsentRow r) => $"{r.App.DisplayName} · {r.Api?.DisplayName} · {r.Permission}";

    internal static ServicePrincipal ParseSp(JsonNode n)
        => new(n.Str("id") ?? "", n.Str("appId") ?? "", n.Str("displayName") ?? n.Str("appId") ?? "", n.Str("appOwnerOrganizationId"));

    private static string Error(ApiResponse r) => $"{r.ErrorText} {ErrorHint(r.ErrorCode, r.ErrorMessage)}".Trim();

    internal static string? ErrorHint(string? code, string? message) => $"{code} {message}" switch
    {
        var s when code == "AuthenticationFailed" && ConsentRegex().IsMatch(s) =>
            "Microsoft Graph Command Line Tools needs admin consent for Application.Read.All, DelegatedPermissionGrant.ReadWrite.All and " +
            "AppRoleAssignment.ReadWrite.All: run scripts\\Grant-AccessDeckConsent.ps1 -IncludeAppConsent.",
        var s when DeniedRegex().IsMatch(s) =>
            "Requires an active Cloud Application Administrator or Application Administrator role (Privileged Role Administrator for " +
            "Microsoft Graph application permissions); activate it on the PIM tab.",
        _ => null,
    };

    [GeneratedRegex("AADSTS(65001|65004|90094|90095)|consent", RegexOptions.IgnoreCase)]
    private static partial Regex ConsentRegex();

    [GeneratedRegex("Authorization_RequestDenied|Forbidden|Insufficient privileges", RegexOptions.IgnoreCase)]
    private static partial Regex DeniedRegex();
}
