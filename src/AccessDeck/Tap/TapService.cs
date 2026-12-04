using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AccessDeck.Http;
using AccessDeck.Auth;
using AccessDeck.Config;
using AccessDeck.Pim;

namespace AccessDeck.Tap;

/// <summary>Temporary Access Pass management via Microsoft Graph (port of New-ReusableTap.ps1).</summary>
public sealed partial class TapService(RestClient rest) : ITapBackend
{
    private const string Select = "$select=id,displayName,userPrincipalName";

    public async Task<IReadOnlyList<TapUserRow>> LoadAsync(IReadOnlyList<TrackedUser> users, CancellationToken ct)
    {
        return await Task.WhenAll(users.Select(async u =>
        {
            var resp = await rest.GetAsync(Api.Graph, MethodsUri(u.Id), ct: ct);
            if (!resp.Ok) return new TapUserRow { User = u, Error = $"{resp.ErrorText} {ErrorHint(resp.ErrorCode, resp.ErrorMessage)}".Trim() };
            var now = DateTimeOffset.UtcNow;
            // Graph allows one TAP per user; prefer a usable one if several are ever returned.
            var tap = resp.Body.Items("value").Select(ParseTap)
                .OrderBy(t => t.StateAt(now) == TapState.Active ? 0 : 1)
                .ThenByDescending(t => t.Created ?? DateTimeOffset.MinValue)
                .FirstOrDefault();
            return new TapUserRow { User = u, Tap = tap };
        }));
    }

    public async Task<IReadOnlyList<TrackedUser>> SearchUsersAsync(string query, CancellationToken ct)
    {
        query = query.Trim();
        if (query.Length == 0) return [];
        var v = query.Replace("'", "''");
        var filter = query switch
        {
            _ when Guid.TryParse(query, out _) => $"id eq '{v}'",
            _ when EmailRegex().IsMatch(query) => $"userPrincipalName eq '{v}' or mail eq '{v}'",
            _ => $"startswith(displayName,'{v}') or startswith(userPrincipalName,'{v}') or startswith(mail,'{v}')",
        };
        var resp = await rest.GetAsync(Api.Graph, $"/v1.0/users?$filter={Uri.EscapeDataString(filter)}&{Select}&$top=50", ct: ct);
        if (!resp.Ok) throw new InvalidOperationException(resp.ErrorText);
        return resp.Body.Items("value").Select(ParseUser).OrderBy(u => u.DisplayName).ToList();
    }

    public async Task<(IReadOnlyList<TrackedUser> Users, string? Error)> DiscoverAsync(CancellationToken ct)
    {
        var filter = Uri.EscapeDataString("methodsRegistered/any(m:m eq 'temporaryAccessPass')");
        var resp = await rest.GetAllAsync(Api.Graph,
            $"/v1.0/reports/authenticationMethods/userRegistrationDetails?$filter={filter}&$select=id,userPrincipalName,userDisplayName",
            TokenProvider.Graph("AuditLog.Read.All"), ct);
        if (!resp.Ok)
            return ([], $"{resp.ErrorText} Discovery needs AuditLog.Read.All consent and a Reports Reader, Global Reader or Security Reader role.");
        var users = resp.Body.Items()
            .Select(n => new TrackedUser(n.Str("id") ?? "", n.Str("userPrincipalName") ?? "", n.Str("userDisplayName") ?? n.Str("userPrincipalName") ?? ""))
            .Where(u => u.Id.Length > 0)
            .ToList();
        return (users, null);
    }

    public async Task<IReadOnlyList<TapIssueResult>> IssueAsync(IReadOnlyList<TrackedUser> users, TapRequest request, CancellationToken ct)
    {
        if (request.LifetimeMinutes is < TapRequest.MinMinutes or > TapRequest.MaxMinutes)
            throw new ArgumentOutOfRangeException(nameof(request), "TAP lifetime must be between 10 minutes and 30 days.");

        return await Task.WhenAll(users.Select(async u =>
        {
            var (deleted, deleteError) = await DeleteAllAsync(u, ct);
            if (deleteError is not null) return new TapIssueResult(u, false, "Failed", deleteError, null, null);

            var body = new Dictionary<string, object?> { ["isUsableOnce"] = request.UsableOnce, ["lifetimeInMinutes"] = request.LifetimeMinutes };
            if (request.Start is { } start) body["startDateTime"] = start.ToUniversalTime().ToString("o");
            var resp = await rest.SendAsync(Api.Graph, HttpMethod.Post, MethodsUri(u.Id), body, ct: ct);
            if (!resp.Ok)
            {
                var prefix = deleted > 0 ? $"Previous TAP deleted, new TAP failed. " : "";
                return new TapIssueResult(u, false, "Failed", $"{prefix}{resp.ErrorText} {ErrorHint(resp.ErrorCode, resp.ErrorMessage)}".Trim(), null, null);
            }
            var tap = ParseTap(resp.Body!);
            var detail = tap.UsableOnce && !request.UsableOnce ? "WARNING: tenant policy forced a one-time TAP"
                : deleted > 0 ? $"Replaced {deleted} TAP" : "";
            return new TapIssueResult(u, true, "Created", detail, resp.Body.Str("temporaryAccessPass"), tap);
        }));
    }

    public async Task<IReadOnlyList<ActionResult>> DeleteAsync(IReadOnlyList<TrackedUser> users, CancellationToken ct)
    {
        return await Task.WhenAll(users.Select(async u =>
        {
            var (deleted, error) = await DeleteAllAsync(u, ct);
            return error is not null ? new ActionResult(Label(u), false, "Failed", error)
                : new ActionResult(Label(u), true, deleted > 0 ? "Deleted" : "NoTap", deleted > 0 ? $"Deleted {deleted} TAP" : "User had no TAP");
        }));
    }

    private async Task<(int Deleted, string? Error)> DeleteAllAsync(TrackedUser u, CancellationToken ct)
    {
        var list = await rest.GetAsync(Api.Graph, MethodsUri(u.Id), ct: ct);
        if (!list.Ok) return (0, $"{list.ErrorText} {ErrorHint(list.ErrorCode, list.ErrorMessage)}".Trim());
        var deleted = 0;
        foreach (var id in list.Body.Items("value").Select(t => t.Str("id")).OfType<string>())
        {
            var del = await rest.SendAsync(Api.Graph, HttpMethod.Delete, $"{MethodsUri(u.Id)}/{id}", ct: ct);
            if (!del.Ok && del.StatusCode != 404) return (deleted, $"Could not delete existing TAP: {del.ErrorText} {ErrorHint(del.ErrorCode, del.ErrorMessage)}".Trim());
            deleted++;
        }
        return (deleted, null);
    }

    private static string MethodsUri(string userId) => $"/v1.0/users/{Uri.EscapeDataString(userId)}/authentication/temporaryAccessPassMethods";

    private static string Label(TrackedUser u) => string.IsNullOrEmpty(u.UserPrincipalName) ? u.DisplayName : u.UserPrincipalName;

    internal static TrackedUser ParseUser(JsonNode n)
        => new(n.Str("id") ?? "", n.Str("userPrincipalName") ?? "", n.Str("displayName") ?? n.Str("userPrincipalName") ?? "");

    internal static TapInfo ParseTap(JsonNode n) => new(
        n.Str("id") ?? "",
        n.Date("createdDateTime"),
        n.Date("startDateTime"),
        n.Int("lifetimeInMinutes"),
        n.Bool("isUsableOnce") ?? false,
        n.Bool("isUsable"),
        n.Str("methodUsabilityReason"));

    internal static string? ErrorHint(string? code, string? message) => $"{code} {message}" switch
    {
        var s when DeniedRegex().IsMatch(s) => "Requires an active Authentication Administrator role (Privileged Authentication Administrator for admin users); activate it on the PIM tab.",
        var s when OnceRegex().IsMatch(s) => "Tenant TAP policy enforces one-time use; allow reusable TAPs in the policy.",
        var s when LifetimeRegex().IsMatch(s) => "Requested lifetime is outside the tenant TAP policy bounds.",
        _ => null,
    };

    [GeneratedRegex(@"^[^\s@]+@[^\s@]+$")]
    private static partial Regex EmailRegex();

    [GeneratedRegex("Authorization_RequestDenied|Forbidden|Insufficient privileges", RegexOptions.IgnoreCase)]
    private static partial Regex DeniedRegex();

    [GeneratedRegex("usable ?once|isUsableOnce|one-time", RegexOptions.IgnoreCase)]
    private static partial Regex OnceRegex();

    [GeneratedRegex("lifetime|duration", RegexOptions.IgnoreCase)]
    private static partial Regex LifetimeRegex();
}
