using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using AccessDeck.Http;
using AccessDeck.Config;

namespace AccessDeck.Pim;

/// <summary>
/// Entra ID roles via Microsoft Graph, Azure resource roles via ARM. Lists every eligibility of the signed-in
/// user (config roles become favorites), reads PIM policies, and (de)activates roles concurrently.
/// </summary>
public sealed partial class PimService(RestClient rest, AppConfig config, string principalId, bool azureEnabled = true) : IPimBackend
{
    private const string ArmApi = "api-version=2020-10-01";

    public async Task<PimSnapshot> LoadAsync(CancellationToken ct)
    {
        var snap = new PimSnapshot();
        var eligTask = rest.GetAllAsync(Api.Graph, "/v1.0/roleManagement/directory/roleEligibilitySchedules/filterByCurrentUser(on='principal')?$expand=roleDefinition", ct: ct);
        var activeTask = rest.GetAllAsync(Api.Graph, "/v1.0/roleManagement/directory/roleAssignmentScheduleInstances/filterByCurrentUser(on='principal')?$expand=roleDefinition", ct: ct);
        var azureTask = LoadAzureAsync(snap.Warnings, ct);
        await Task.WhenAll(eligTask, activeTask, azureTask);

        var elig = await eligTask;
        var active = await activeTask;
        if (!elig.Ok || !active.Ok)
        {
            var failed = elig.Ok ? active : elig;
            snap.Warnings.Add($"Entra roles unavailable: {failed.ErrorText}");
        }
        else
        {
            snap.Eligible.AddRange(elig.Body.Items().Select(ParseEntraEligible));
            snap.Active.AddRange(active.Body.Items().Select(ParseEntraActive));
        }

        var (azureElig, azureActive) = await azureTask;
        snap.Eligible.AddRange(azureElig);
        snap.Active.AddRange(azureActive);

        Finalize(snap);
        return snap;
    }

    private void Finalize(PimSnapshot snap)
    {
        // Group-based and direct eligibility for the same role/scope collapse into one row (direct wins).
        var eligible = snap.Eligible
            .GroupBy(e => e.Key)
            .Select(g => g.OrderBy(e => e.MemberType == "Direct" ? 0 : 1).First())
            .ToList();
        var activeByKey = snap.Active.GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.End ?? DateTimeOffset.MaxValue).First());
        foreach (var e in eligible)
        {
            e.ActiveAssignment = activeByKey.GetValueOrDefault(e.Key);
        }

        foreach (var fav in config.EntraFavorites.Where(f => !eligible.Any(e => e.Kind == RoleKind.Entra && e.Favorite && e.RoleName.Equals(f.Role, StringComparison.OrdinalIgnoreCase))))
            snap.Warnings.Add($"Configured Entra role '{fav.Role}' has no matching eligibility.");
        foreach (var fav in config.AzureFavorites.Where(f => !eligible.Any(e => e.Kind == RoleKind.Azure && e.Favorite && e.RoleName.Equals(f.Role, StringComparison.OrdinalIgnoreCase))))
            snap.Warnings.Add($"Configured Azure role '{fav.Role}' ({fav.Subscription ?? fav.Scope}) has no matching eligibility.");

        snap.Eligible.Clear();
        // Grouped by kind (directory roles first), favorites first within each group.
        snap.Eligible.AddRange(eligible.OrderBy(e => e.Kind).ThenByDescending(e => e.Favorite).ThenBy(e => e.RoleName).ThenBy(e => e.ScopeDisplay));
        var active = snap.Active.OrderBy(a => a.Kind).ThenByDescending(a => a.IsActivated).ThenBy(a => a.RoleName).ThenBy(a => a.ScopeDisplay).ToList();
        snap.Active.Clear();
        snap.Active.AddRange(active);
    }

    #region Parsing

    private EligibleRole ParseEntraEligible(JsonNode n)
    {
        var name = n.Str("roleDefinition.displayName") ?? n.Str("roleDefinitionId") ?? "?";
        var scope = n.Str("directoryScopeId") ?? "/";
        return new EligibleRole
        {
            Kind = RoleKind.Entra,
            RoleName = name,
            RoleDefinitionId = n.Str("roleDefinitionId") ?? "",
            Scope = scope,
            ScopeDisplay = EntraScopeDisplay(scope),
            MemberType = n.Str("memberType"),
            Start = n.Date("scheduleInfo.startDateTime"),
            End = n.Date("scheduleInfo.expiration.endDateTime"),
            Favorite = config.EntraFavorites.Any(f => f.Role.Equals(name, StringComparison.OrdinalIgnoreCase)
                                                      && string.Equals(f.DirectoryScopeId ?? "/", scope, StringComparison.OrdinalIgnoreCase)),
        };
    }

    private static ActiveRole ParseEntraActive(JsonNode n)
    {
        var scope = n.Str("directoryScopeId") ?? "/";
        return new ActiveRole
        {
            Kind = RoleKind.Entra,
            RoleName = n.Str("roleDefinition.displayName") ?? n.Str("roleDefinitionId") ?? "?",
            RoleDefinitionId = n.Str("roleDefinitionId") ?? "",
            Scope = scope,
            ScopeDisplay = EntraScopeDisplay(scope),
            MemberType = n.Str("memberType"),
            AssignmentType = n.Str("assignmentType") ?? "Assigned",
            Start = n.Date("startDateTime"),
            End = n.Date("endDateTime"),
        };
    }

    private EligibleRole ParseAzureEligible(JsonNode n)
    {
        var p = n.At("properties");
        var name = p.Str("expandedProperties.roleDefinition.displayName") ?? "?";
        var scope = (p.Str("scope") ?? "").TrimEnd('/');
        var scopeName = p.Str("expandedProperties.scope.displayName");
        return new EligibleRole
        {
            Kind = RoleKind.Azure,
            RoleName = name,
            RoleDefinitionId = p.Str("roleDefinitionId") ?? "",
            Scope = scope,
            ScopeDisplay = AzureScopeDisplay(scope, scopeName, p.Str("expandedProperties.scope.type")),
            MemberType = p.Str("memberType"),
            Start = p.Date("startDateTime"),
            End = p.Date("endDateTime"),
            EligibilityScheduleId = p.Str("roleEligibilityScheduleId"),
            Favorite = config.AzureFavorites.Any(f => f.Role.Equals(name, StringComparison.OrdinalIgnoreCase) && AzureScopeMatches(f, scope, scopeName)),
        };
    }

    private static ActiveRole ParseAzureActive(JsonNode n)
    {
        var p = n.At("properties");
        var scope = (p.Str("scope") ?? "").TrimEnd('/');
        return new ActiveRole
        {
            Kind = RoleKind.Azure,
            RoleName = p.Str("expandedProperties.roleDefinition.displayName") ?? "?",
            RoleDefinitionId = p.Str("roleDefinitionId") ?? "",
            Scope = scope,
            ScopeDisplay = AzureScopeDisplay(scope, p.Str("expandedProperties.scope.displayName"), p.Str("expandedProperties.scope.type")),
            MemberType = p.Str("memberType"),
            AssignmentType = p.Str("assignmentType") ?? "Assigned",
            Start = p.Date("startDateTime"),
            End = p.Date("endDateTime"),
        };
    }

    internal static bool AzureScopeMatches(FavoriteRole fav, string scope, string? scopeName)
    {
        if (fav.Scope is { } s) return s.Equals(scope, StringComparison.OrdinalIgnoreCase);
        if (fav.Subscription is not { } sub) return false;
        if (Guid.TryParse(sub, out _)) return scope.Equals($"/subscriptions/{sub}", StringComparison.OrdinalIgnoreCase);
        return SubscriptionScopeRegex().IsMatch(scope) && sub.Equals(scopeName, StringComparison.OrdinalIgnoreCase);
    }

    internal static string EntraScopeDisplay(string scope) => scope switch
    {
        "/" => "Tenant",
        _ when scope.StartsWith("/administrativeUnits/", StringComparison.OrdinalIgnoreCase) => $"AU {scope.Split('/')[^1]}",
        _ => scope,
    };

    internal static string AzureScopeDisplay(string scope, string? name, string? type)
    {
        var kind = type?.ToLowerInvariant() switch
        {
            "subscription" => "sub",
            "resourcegroup" => "RG",
            "managementgroup" => "MG",
            "resource" => "resource",
            null or "" => null,
            var other => other,
        };
        if (name is null) return scope;
        return kind is null ? name : $"{name} ({kind})";
    }

    [GeneratedRegex("^/subscriptions/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex SubscriptionScopeRegex();

    #endregion

    private async Task<(List<EligibleRole>, List<ActiveRole>)> LoadAzureAsync(List<string> warnings, CancellationToken ct)
    {
        if (!azureEnabled) return ([], []);
        // Tenant-wide asTarget() lists eligibilities at every scope (management groups, subscriptions, RGs, resources).
        var eligTask = rest.GetAllAsync(Api.Arm, $"/providers/Microsoft.Authorization/roleEligibilityScheduleInstances?{ArmApi}&$filter=asTarget()", ct: ct);
        var activeTask = rest.GetAllAsync(Api.Arm, $"/providers/Microsoft.Authorization/roleAssignmentScheduleInstances?{ArmApi}&$filter=asTarget()", ct: ct);
        var elig = await eligTask;
        var active = await activeTask;

        IEnumerable<JsonNode> eligItems, activeItems;
        if (elig.Ok && active.Ok)
        {
            eligItems = elig.Body.Items();
            activeItems = active.Body.Items();
        }
        else
        {
            var failed = elig.Ok ? active : elig;
            if (failed.ErrorCode == "AuthenticationFailed")
            {
                warnings.Add($"Azure roles unavailable (sign-in failed): {failed.ErrorMessage}");
                return ([], []);
            }

            // Fall back to querying each visible subscription.
            var subs = await rest.GetAllAsync(Api.Arm, "/subscriptions?api-version=2022-12-01", ct: ct);
            if (!subs.Ok)
            {
                warnings.Add($"Azure roles unavailable: {failed.ErrorText}");
                return ([], []);
            }
            var perSub = subs.Body.Items().Select(s => s.Str("id")).Where(id => id is not null).Select(async id =>
            {
                var e = rest.GetAllAsync(Api.Arm, $"{id}/providers/Microsoft.Authorization/roleEligibilityScheduleInstances?{ArmApi}&$filter=asTarget()", ct: ct);
                var a = rest.GetAllAsync(Api.Arm, $"{id}/providers/Microsoft.Authorization/roleAssignmentScheduleInstances?{ArmApi}&$filter=asTarget()", ct: ct);
                return (Elig: await e, Active: await a);
            }).ToList();
            var results = await Task.WhenAll(perSub);
            foreach (var bad in results.SelectMany(r => new[] { r.Elig, r.Active }).Where(r => !r.Ok).Take(1))
                warnings.Add($"Some Azure subscriptions could not be read: {bad.ErrorText}");
            eligItems = results.Where(r => r.Elig.Ok).SelectMany(r => r.Elig.Body.Items()).DistinctBy(n => n.Str("id"));
            activeItems = results.Where(r => r.Active.Ok).SelectMany(r => r.Active.Body.Items()).DistinctBy(n => n.Str("id"));
        }
        return (eligItems.Select(ParseAzureEligible).ToList(), activeItems.Select(ParseAzureActive).ToList());
    }

    #region Policies

    public async Task LoadPoliciesAsync(IReadOnlyList<EligibleRole> roles, CancellationToken ct)
    {
        await Task.WhenAll(roles.Where(r => r.Policy is null).Select(async r =>
        {
            if (r.Kind == RoleKind.Entra)
            {
                var filter = Uri.EscapeDataString($"scopeId eq '/' and scopeType eq 'DirectoryRole' and roleDefinitionId eq '{r.RoleDefinitionId}'");
                var resp = await rest.GetAsync(Api.Graph, $"/v1.0/policies/roleManagementPolicyAssignments?$filter={filter}&$expand=policy($expand=rules)", ct: ct);
                r.Policy = resp.Ok ? ParsePolicy(resp.Body.Items("value").FirstOrDefault().At("policy.rules")) : new RolePolicy { Error = resp.ErrorText };
            }
            else
            {
                var filter = Uri.EscapeDataString($"roleDefinitionId eq '{r.RoleDefinitionId}'");
                var resp = await rest.GetAllAsync(Api.Arm, $"{r.Scope}/providers/Microsoft.Authorization/roleManagementPolicyAssignments?{ArmApi}&$filter={filter}", ct: ct);
                r.Policy = resp.Ok ? ParsePolicy(resp.Body.Items().FirstOrDefault().At("properties.effectiveRules")) : new RolePolicy { Error = resp.ErrorText };
            }
        }));
    }

    /// <summary>Reads end-user activation rules; Graph and ARM share rule ids and shapes.</summary>
    internal static RolePolicy ParsePolicy(JsonNode? rules)
    {
        var byId = rules.Items().Where(r => r.Str("id") is not null).GroupBy(r => r.Str("id")!).ToDictionary(g => g.Key, g => g.First());
        var expiration = byId.GetValueOrDefault("Expiration_EndUser_Assignment");
        var enablement = byId.GetValueOrDefault("Enablement_EndUser_Assignment");
        var approval = byId.GetValueOrDefault("Approval_EndUser_Assignment");
        var authContext = byId.GetValueOrDefault("AuthenticationContext_EndUser_Assignment");
        var enabled = enablement.Strings("enabledRules").ToHashSet(StringComparer.OrdinalIgnoreCase);

        TimeSpan? max = null;
        if (expiration.Str("maximumDuration") is { } iso)
        {
            try { max = XmlConvert.ToTimeSpan(iso); } catch (FormatException) { }
        }
        return new RolePolicy
        {
            MaxDuration = max,
            RequiresJustification = enabled.Contains("Justification"),
            RequiresTicket = enabled.Contains("Ticketing"),
            RequiresMfa = enabled.Contains("MultiFactorAuthentication"),
            RequiresApproval = approval.Bool("setting.isApprovalRequired") == true,
            AuthenticationContext = authContext.Bool("isEnabled") == true ? authContext.Str("claimValue") ?? "enabled" : null,
        };
    }

    #endregion

    #region Activation / deactivation

    public async Task<IReadOnlyList<ActionResult>> ActivateAsync(IReadOnlyList<EligibleRole> roles, ActivationRequest request, CancellationToken ct)
    {
        await LoadPoliciesAsync(roles, ct);
        return await Task.WhenAll(roles.Select(r => ActivateOneAsync(r, request, ct)));
    }

    private async Task<ActionResult> ActivateOneAsync(EligibleRole role, ActivationRequest request, CancellationToken ct)
    {
        if (role.ActiveAssignment is { } current)
            return new ActionResult(role.Label, true, "AlreadyActive", current.End is null ? "Permanent assignment" : $"Until {Format.Local(current.End)}");

        var duration = request.Duration;
        var note = "";
        if (role.Policy?.MaxDuration is { } max && duration > max)
        {
            duration = max;
            note = $" (clamped to policy maximum {Format.Duration(max)})";
        }

        var ticket = string.IsNullOrWhiteSpace(request.TicketNumber) ? null
            : new Dictionary<string, object?> { ["ticketNumber"] = request.TicketNumber, ["ticketSystem"] = request.TicketSystem };
        ApiResponse resp;
        string? status;
        if (role.Kind == RoleKind.Entra)
        {
            var body = new Dictionary<string, object?>
            {
                ["action"] = "selfActivate",
                ["principalId"] = principalId,
                ["roleDefinitionId"] = role.RoleDefinitionId,
                ["directoryScopeId"] = role.Scope,
                ["justification"] = request.Justification,
                ["scheduleInfo"] = ScheduleInfo(duration, "afterDuration"),
            };
            if (ticket is not null) body["ticketInfo"] = ticket;
            resp = await rest.SendAsync(Api.Graph, HttpMethod.Post, "/v1.0/roleManagement/directory/roleAssignmentScheduleRequests", body, ct: ct);
            status = resp.Body.Str("status");
        }
        else
        {
            var properties = new Dictionary<string, object?>
            {
                ["principalId"] = principalId,
                ["roleDefinitionId"] = role.RoleDefinitionId,
                ["requestType"] = "SelfActivate",
                ["linkedRoleEligibilityScheduleId"] = role.EligibilityScheduleId,
                ["justification"] = request.Justification,
                ["scheduleInfo"] = ScheduleInfo(duration, "AfterDuration"),
            };
            if (ticket is not null) properties["ticketInfo"] = ticket;
            resp = await rest.SendAsync(Api.Arm, HttpMethod.Put,
                $"{role.Scope}/providers/Microsoft.Authorization/roleAssignmentScheduleRequests/{Guid.NewGuid()}?{ArmApi}",
                new Dictionary<string, object?> { ["properties"] = properties }, ct: ct);
            status = resp.Body.Str("properties.status");
        }

        if (resp.Ok) return new ActionResult(role.Label, true, status ?? "Submitted", $"Activated for {Format.Duration(duration)}{note}");
        if (resp.ErrorCode == "RoleAssignmentExists") return new ActionResult(role.Label, true, "AlreadyActive", "Role is already active");
        return Failure(role.Label, resp);
    }

    public async Task<IReadOnlyList<ActionResult>> DeactivateAsync(IReadOnlyList<ActiveRole> roles, CancellationToken ct)
    {
        return await Task.WhenAll(roles.Select(async role =>
        {
            if (!role.IsActivated) return new ActionResult(role.Label, false, "Skipped", "Permanent assignment; only PIM activations can be deactivated.");
            ApiResponse resp;
            string? status;
            if (role.Kind == RoleKind.Entra)
            {
                var body = new Dictionary<string, object?>
                {
                    ["action"] = "selfDeactivate",
                    ["principalId"] = principalId,
                    ["roleDefinitionId"] = role.RoleDefinitionId,
                    ["directoryScopeId"] = role.Scope,
                };
                resp = await rest.SendAsync(Api.Graph, HttpMethod.Post, "/v1.0/roleManagement/directory/roleAssignmentScheduleRequests", body, ct: ct);
                status = resp.Body.Str("status");
            }
            else
            {
                var properties = new Dictionary<string, object?>
                {
                    ["principalId"] = principalId,
                    ["roleDefinitionId"] = role.RoleDefinitionId,
                    ["requestType"] = "SelfDeactivate",
                };
                resp = await rest.SendAsync(Api.Arm, HttpMethod.Put,
                    $"{role.Scope}/providers/Microsoft.Authorization/roleAssignmentScheduleRequests/{Guid.NewGuid()}?{ArmApi}",
                    new Dictionary<string, object?> { ["properties"] = properties }, ct: ct);
                status = resp.Body.Str("properties.status");
            }
            return resp.Ok ? new ActionResult(role.Label, true, status ?? "Submitted", "Deactivated") : Failure(role.Label, resp);
        }));
    }

    private static Dictionary<string, object?> ScheduleInfo(TimeSpan duration, string type)
    {
        var expiration = new Dictionary<string, object?> { ["type"] = type, ["duration"] = XmlConvert.ToString(duration) };
        if (type == "AfterDuration") expiration["endDateTime"] = null;
        return new Dictionary<string, object?> { ["startDateTime"] = DateTime.UtcNow.ToString("o"), ["expiration"] = expiration };
    }

    private static ActionResult Failure(string label, ApiResponse resp)
        => new(label, false, "Failed", $"{resp.ErrorText} {ErrorHint(resp.ErrorCode, resp.ErrorMessage)}".Trim());

    internal static string? ErrorHint(string? code, string? message) => $"{code} {message}" switch
    {
        var s when AcrsRegex().IsMatch(s) => "Policy requires MFA / authentication context; complete the sign-in prompt or restart with --sign-out.",
        var s when s.Contains("PendingRoleAssignmentRequest", StringComparison.OrdinalIgnoreCase) => "A request is already pending (likely awaiting approval).",
        var s when s.Contains("ActiveDurationTooShort", StringComparison.OrdinalIgnoreCase) => "Roles must stay active at least 5 minutes before deactivation.",
        var s when s.Contains("JustificationRule", StringComparison.OrdinalIgnoreCase) => "Policy requires a justification.",
        var s when s.Contains("TicketingRule", StringComparison.OrdinalIgnoreCase) => "Policy requires ticket information.",
        var s when s.Contains("ExpirationRule", StringComparison.OrdinalIgnoreCase) => "Requested duration violates policy; lower the duration.",
        _ => null,
    };

    [GeneratedRegex("Acrs|claims|MFA|multi-?factor|AuthenticationContext", RegexOptions.IgnoreCase)]
    private static partial Regex AcrsRegex();

    #endregion
}
