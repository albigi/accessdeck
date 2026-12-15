using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AccessDeck.Auth;
using AccessDeck.Config;
using AccessDeck.Consent;
using AccessDeck.Http;
using AccessDeck.Pim;
using AccessDeck.Tap;
using AccessDeck.Ui;
using AccessDeck.Update;

namespace AccessDeck.Tests;

public sealed class CoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2025, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("adele@fabrikam.com", true)]
    [InlineData("ADELE@fabrikam.com", true)]
    [InlineData("adele_fabrikam.com#EXT#@contoso.onmicrosoft.com", true)]
    [InlineData("live.com#adele@fabrikam.com", true)]
    [InlineData("someone@fabrikam.com", false)]
    [InlineData("xadele_fabrikam.com#EXT#@contoso.onmicrosoft.com", false)]
    public void Identity_MatchesMemberAndGuestForms(string actual, bool expected)
        => Assert.Equal(expected, Identity.Matches("adele@fabrikam.com", [null, actual]));

    [Fact]
    public void Options_CommandLineOverridesEnvironment()
    {
        var env = new Dictionary<string, string>
        {
            ["ACCESSDECK_TENANT"] = "env-tenant",
            ["ACCESSDECK_ROLE"] = "Global Reader; User Administrator",
            ["ACCESSDECK_TAP_USER"] = "a@contoso.com,b@contoso.com",
            ["ACCESSDECK_NO_AZURE"] = "1",
            ["ACCESSDECK_AUTH"] = "devicecode",
        };

        var o = Options.Parse(["--tenant=cli-tenant", "-r", "Security Reader", "-d", "1.5", "--tab", "TAP"], env.GetValueOrDefault);

        Assert.Equal("cli-tenant", o.TenantId);
        Assert.Equal("Security Reader", Assert.Single(o.EntraRoles).Role);
        Assert.Equal(["a@contoso.com", "b@contoso.com"], o.TapUsers);
        Assert.Equal((false, AuthMode.DeviceCode, 1.5, StartTab.Tap), (o.Azure, o.Auth, o.DurationHours, o.Tab));
    }

    [Theory]
    [InlineData("--duration", "0")]
    [InlineData("--auth", "kerberos")]
    [InlineData("--azure-role", "Owner")]
    [InlineData("--bogus", "x")]
    [InlineData("--tenant", null)]
    public void Options_RejectsInvalidArguments(string name, string? value)
        => Assert.Throws<OptionsException>(() => Options.Parse(value is null ? [name] : [name, value], _ => null));

    [Fact]
    public void Options_RejectsInvalidEnvironmentValueNamingTheVariable()
    {
        var ex = Assert.Throws<OptionsException>(() => Options.Parse([], n => n == "ACCESSDECK_TAP_ONCE" ? "maybe" : null));
        Assert.StartsWith("ACCESSDECK_TAP_ONCE", ex.Message);
    }

    [Fact]
    public void Options_ParsesAzureRoleScopes()
    {
        Assert.Equal(new FavoriteRole("Owner", Subscription: "My Sub"), Options.ParseAzureRole("Owner@My Sub"));
        Assert.Equal(new FavoriteRole("Reader", Scope: "/subscriptions/1/resourceGroups/rg"), Options.ParseAzureRole("Reader@/subscriptions/1/resourceGroups/rg/"));
    }

    [Fact]
    public void AppConfig_Resolve_AppliesOptionsOverFile()
    {
        var dir = Directory.CreateTempSubdirectory("accessdeck-cfg").FullName;
        var path = Path.Combine(dir, "accessdeck.json");
        File.WriteAllText(path, """
            {
              "tenantId": "file-tenant", "auth": "browser", "azure": false, "startTab": "tap", "updateCheck": false,
              "defaults": { "justification": "file", "durationHours": 4 },
              "entraRoles": [ "Global Reader" ],
              "tap": { "users": [ "adele@contoso.com" ] }
            }
            """);

        var fromFile = AppConfig.Resolve(Options.Parse(["-c", path], _ => null));
        Assert.Equal(("file-tenant", AuthMode.Browser, false, StartTab.Tap, false), (fromFile.TenantId, fromFile.Auth, fromFile.Azure, fromFile.StartTab, fromFile.UpdateCheck));

        var cfg = AppConfig.Resolve(Options.Parse(["-c", path, "-t", "cli", "-j", "cli", "-r", "global reader", "-r", "User Administrator",
            "--tap-user", "ADELE@contoso.com", "--tap-user", "bob@contoso.com"], _ => null));
        Assert.Equal(("cli", "cli", 4.0), (cfg.TenantId, cfg.Defaults.Justification, cfg.Defaults.DurationHours));
        Assert.Equal(["Global Reader", "User Administrator"], cfg.EntraFavorites.Select(f => f.Role));
        Assert.Equal(["adele@contoso.com", "bob@contoso.com"], cfg.TapUsers.Select(u => u.UserPrincipalName));

        var bare = AppConfig.Resolve(Options.Parse(["--no-config", "-c", path], _ => null));
        Assert.Equal(("", AuthMode.Broker, null, true), (bare.TenantId, bare.Auth, bare.SourcePath, bare.UpdateCheck));
        Assert.False(AppConfig.Resolve(Options.Parse(["--no-config", "--no-update-check"], _ => null)).UpdateCheck);

        Assert.Throws<OptionsException>(() => AppConfig.Resolve(Options.Parse(["-c", Path.Combine(dir, "missing.json")], _ => null)));

        File.WriteAllText(path, """{ "startTab": "3" }""");
        Assert.Throws<InvalidDataException>(() => AppConfig.Load(path));
    }

    [Fact]
    public void ParsePolicy_ReadsEndUserActivationRules()
    {
        var rules = JsonNode.Parse("""
            [
              { "id": "Expiration_EndUser_Assignment", "maximumDuration": "PT4H" },
              { "id": "Enablement_EndUser_Assignment", "enabledRules": ["Justification", "MultiFactorAuthentication", "Ticketing"] },
              { "id": "Approval_EndUser_Assignment", "setting": { "isApprovalRequired": true } },
              { "id": "AuthenticationContext_EndUser_Assignment", "isEnabled": true, "claimValue": "c1" },
              { "id": "Expiration_Admin_Assignment", "maximumDuration": "P365D" }
            ]
            """);

        var p = PimService.ParsePolicy(rules);

        Assert.Equal(TimeSpan.FromHours(4), p.MaxDuration);
        Assert.True(p.RequiresJustification);
        Assert.True(p.RequiresMfa);
        Assert.True(p.RequiresTicket);
        Assert.True(p.RequiresApproval);
        Assert.Equal("c1", p.AuthenticationContext);
    }

    [Fact]
    public void ParsePolicy_ToleratesMissingAndInvalidRules()
    {
        var p = PimService.ParsePolicy(JsonNode.Parse("""[{ "id": "Expiration_EndUser_Assignment", "maximumDuration": "bogus" }]"""));
        Assert.Null(p.MaxDuration);
        Assert.False(p.RequiresJustification || p.RequiresMfa || p.RequiresApproval);
        Assert.Null(p.AuthenticationContext);
    }

    [Theory]
    [InlineData(null, "Contoso-Dev", "/subscriptions/11111111-1111-1111-1111-111111111111", "Contoso-Dev", true)]
    [InlineData(null, "contoso-dev", "/subscriptions/11111111-1111-1111-1111-111111111111", "Contoso-Dev", true)]
    [InlineData(null, "Contoso-Dev", "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg", "Contoso-Dev", false)]
    [InlineData(null, "11111111-1111-1111-1111-111111111111", "/subscriptions/11111111-1111-1111-1111-111111111111", "other", true)]
    [InlineData("/subscriptions/1/resourceGroups/rg", null, "/SUBSCRIPTIONS/1/resourceGroups/rg", null, true)]
    [InlineData(null, null, "/subscriptions/1", "x", false)]
    public void AzureScopeMatches_BySubscriptionNameIdOrScope(string? scope, string? subscription, string actualScope, string? scopeName, bool expected)
        => Assert.Equal(expected, PimService.AzureScopeMatches(new FavoriteRole("Owner", Subscription: subscription, Scope: scope), actualScope, scopeName));

    [Theory]
    [InlineData("Expired", null, TapState.Expired)]
    [InlineData("OneTimeUsed", null, TapState.Used)]
    [InlineData(null, -60, TapState.Active)]
    [InlineData(null, 60, TapState.NotYetValid)]
    [InlineData(null, -600, TapState.Expired)]
    public void TapInfo_StateAt(string? reason, int? startOffsetMinutes, TapState expected)
    {
        var tap = new TapInfo("t", Now.AddDays(-1), startOffsetMinutes is { } m ? Now.AddMinutes(m) : null, 480, false, null, reason);
        Assert.Equal(expected, tap.StateAt(Now));
    }

    [Fact]
    public void TapInfo_EndUsesCreatedWhenStartMissing()
    {
        var tap = new TapInfo("t", Now, null, 90, false, true, "EnabledByPolicy");
        Assert.Equal(Now.AddMinutes(90), tap.End);
        Assert.Equal(TapState.Active, tap.StateAt(Now));
        Assert.Equal(TapState.Expired, tap.StateAt(Now.AddHours(2)));
    }

    [Fact]
    public void AppConfig_LoadsScriptConfigWithBothEntraRoleForms()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("accessdeck-cfg").FullName, "pim-config.json");
        File.WriteAllText(path, """
            {
              // comments and trailing commas are tolerated
              "tenantId": "t1",
              "defaults": { "justification": "j", "durationHours": 2 },
              "entraRoles": [ "Global Reader", { "role": "User Administrator" }, { "role": "Off", "enabled": false } ],
              "azureRoles": [ { "role": "Owner", "subscription": "Contoso-Dev" }, { "role": "Reader", "scope": "/subscriptions/1/" } ],
              "tap": { "lifetimeHours": 1.5, "usableOnce": true },
            }
            """);

        var cfg = AppConfig.Load(path);

        Assert.Equal("t1", cfg.TenantId);
        Assert.Equal(("j", 2.0), (cfg.Defaults.Justification, cfg.Defaults.DurationHours));
        Assert.Equal(["Global Reader", "User Administrator"], cfg.EntraFavorites.Select(f => f.Role));
        Assert.All(cfg.EntraFavorites, f => Assert.Equal("/", f.DirectoryScopeId));
        Assert.Equal("Contoso-Dev", cfg.AzureFavorites[0].Subscription);
        Assert.Equal("/subscriptions/1", cfg.AzureFavorites[1].Scope);
        Assert.Equal((1.5, true), (cfg.Tap.LifetimeHours, cfg.Tap.UsableOnce));
    }

    [Fact]
    public void AppConfig_LoadsShippedExample()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "accessdeck.example.json"))) dir = dir.Parent;
        Assert.NotNull(dir);

        var cfg = AppConfig.Load(Path.Combine(dir.FullName, "accessdeck.example.json"));

        Assert.Equal("contoso.onmicrosoft.com", cfg.TenantId);
        Assert.Equal(["User Administrator", "Authentication Administrator"], cfg.EntraFavorites.Select(f => f.Role));
        Assert.Equal(2, cfg.AzureFavorites.Count);
        Assert.Equal(2, cfg.TapUsers.Count);
    }

    [Fact]
    public void AppConfig_SaveTapUsers_KeepsOtherSettingsAndRoundTrips()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("accessdeck-cfg").FullName, "pim-config.json");
        File.WriteAllText(path, """
            {
              "tenantId": "t1",
              "entraRoles": [ "Global Reader" ],
              "tap": { "lifetimeHours": 2, "users": [ "old@contoso.com" ] }
            }
            """);
        TrackedUser[] users =
        [
            new("11111111-0000-0000-0000-000000000001", "adele@contoso.com", "Adele Vance"),
            new("bob@contoso.com", "bob@contoso.com", "bob@contoso.com"),
        ];

        AppConfig.SaveTapUsers(path, users, "ignored");
        var cfg = AppConfig.Load(path);

        Assert.Equal("t1", cfg.TenantId);
        Assert.Equal("Global Reader", Assert.Single(cfg.EntraFavorites).Role);
        Assert.Equal(2, cfg.Tap.LifetimeHours);
        Assert.Equal(users, cfg.TapUsers);
    }

    [Fact]
    public void AppConfig_SaveTapUsers_CreatesLoadableFile()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("accessdeck-cfg").FullName, "sub", "new.json");

        AppConfig.SaveTapUsers(path, [new("bob@contoso.com", "bob@contoso.com", "bob@contoso.com")], "t9");

        var cfg = AppConfig.Load(path);
        Assert.Equal("t9", cfg.TenantId);
        Assert.Equal("bob@contoso.com", Assert.Single(cfg.TapUsers).UserPrincipalName);
    }

    [Fact]
    public void AppState_Track_DedupesByIdOrUpn()
    {
        var state = new AppState();
        state.TrackedTapUsers.Add(new("id-1", "adele@contoso.com", "Adele"));

        var added = state.Track(
        [
            new("ADELE@contoso.com", "ADELE@contoso.com", "ADELE@contoso.com"),
            new("id-1", "other@contoso.com", "x"),
            new("bob@contoso.com", "bob@contoso.com", "bob@contoso.com"),
            new("id-2", "BOB@contoso.com", "Bob"),
        ]);

        Assert.Equal("bob@contoso.com", Assert.Single(added).Id);
        Assert.Equal(2, state.TrackedTapUsers.Count);
    }

    [Theory]
    [InlineData("+2h", 120)]
    [InlineData("+30m", 30)]
    [InlineData("+1d", 1440)]
    [InlineData("+1.5h", 90)]
    public void ParseStart_RelativeOffsets(string text, int minutes)
        => Assert.Equal(Now.AddMinutes(minutes), Dialogs.ParseStart(text, Now));

    [Theory]
    [InlineData("+2x")]
    [InlineData("+-1h")]
    [InlineData("tomorrow-ish")]
    public void ParseStart_RejectsGarbage(string text) => Assert.Null(Dialogs.ParseStart(text, Now));

    [Fact]
    public void ParseStart_AbsoluteIsLocalTime()
    {
        var parsed = Dialogs.ParseStart("2030-01-02 03:04", Now);
        Assert.Equal(new DateTime(2030, 1, 2, 3, 4, 0), parsed!.Value.DateTime);
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(new DateTime(2030, 1, 2, 3, 4, 0)), parsed.Value.Offset);
    }

    [Theory]
    [InlineData(90, "1h 30m")]
    [InlineData(480, "8h")]
    [InlineData(5, "5m")]
    [InlineData(3000, "2d 2h")]
    public void FormatDuration(int minutes, string expected) => Assert.Equal(expected, Format.Duration(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void ExtractClaims_FromPimAcrsMessage()
    {
        var claims = """{"access_token":{"acrs":{"essential":true,"value":"c1"}}}""";
        var message = $"The role assignment requires authentication context. &claims={Uri.EscapeDataString(claims)}";
        Assert.Equal(claims, RestClient.ExtractClaims(new ApiResponse(false, 400, null, "RoleAssignmentRequestAcrsValidationFailed", message)));
        Assert.Null(RestClient.ExtractClaims(new ApiResponse(false, 400, null, "x", "claims=notjson")));
        Assert.Null(RestClient.ExtractClaims(new ApiResponse(true, 200, null, null, message)));
    }

    [Fact]
    public void ReadClaims_DecodesBase64UrlPayload()
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"oid":"o-1","upn":"a@b.c","exp":1}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var claims = TokenProvider.ReadClaims($"e30.{payload}.sig");
        Assert.Equal("o-1", claims["oid"]);
        Assert.Equal("a@b.c", claims["UPN"]);
        Assert.False(claims.ContainsKey("exp"));
        Assert.Empty(TokenProvider.ReadClaims("not-a-jwt"));
    }

    [Fact]
    public async Task RestClient_PagesRetriesThrottlingAndAnswersClaimsChallenge()
    {
        var tokens = new FakeTokens();
        var stepUpError = new JsonObject { ["error"] = new JsonObject { ["code"] = "RoleAssignmentRequestAcrsValidationFailed", ["message"] = "step up &claims=" + Uri.EscapeDataString("{\"access_token\":{}}") } }.ToJsonString();
        var counts = new Dictionary<string, int>();
        int handlerCalls(HttpRequestMessage r) => counts[r.RequestUri!.AbsolutePath] = counts.GetValueOrDefault(r.RequestUri.AbsolutePath) + 1;
        var handler = new FakeHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/v1.0/items" when req.RequestUri.Query.Contains("page=2") => Json(HttpStatusCode.OK, """{"value":[{"n":3}]}"""),
            "/v1.0/items" => Json(HttpStatusCode.OK, """{"value":[{"n":1},{"n":2}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/items?page=2"}"""),
            "/v1.0/throttled" when handlerCalls(req) == 1 => Json((HttpStatusCode)429, "", retryAfter: TimeSpan.Zero),
            "/v1.0/throttled" => Json(HttpStatusCode.OK, "{}"),
            "/v1.0/stepup" when tokens.Claims.Count == 0 => Json(HttpStatusCode.BadRequest, stepUpError),
            "/v1.0/stepup" => Json(HttpStatusCode.Created, "{}"),
            _ => Json(HttpStatusCode.NotFound, """{"error":{"code":"NotFound","message":"nope"}}"""),
        });
        var rest = new RestClient(tokens, new HttpClient(handler));
        var challenged = 0;
        rest.ClaimsChallenge += _ => challenged++;

        var all = await rest.GetAllAsync(Api.Graph, "/v1.0/items", ct: Ct);
        Assert.True(all.Ok);
        Assert.Equal([1, 2, 3], all.Body!.AsArray().Select(n => n!["n"]!.GetValue<int>()));

        Assert.True((await rest.GetAsync(Api.Graph, "/v1.0/throttled", ct: Ct)).Ok);
        Assert.Equal(2, counts["/v1.0/throttled"]);

        Assert.True((await rest.SendAsync(Api.Graph, HttpMethod.Post, "/v1.0/stepup", new { }, ct: Ct)).Ok);
        Assert.Equal(1, challenged);
        Assert.Equal("""{"access_token":{}}""", Assert.Single(tokens.Claims));

        var missing = await rest.GetAsync(Api.Graph, "/v1.0/missing", ct: Ct);
        Assert.Equal(("NotFound", 404), (missing.ErrorCode, missing.StatusCode));
    }

    [Fact]
    public async Task TapService_IssueReplacesExistingTapAndReturnsCode()
    {
        var calls = new List<string>();
        var handler = new FakeHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
            return req.Method.Method switch
            {
                "GET" => Json(HttpStatusCode.OK, """{"value":[{"id":"old-1"}]}"""),
                "DELETE" => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => Json(HttpStatusCode.Created, """
                    {"id":"new","temporaryAccessPass":"S3cret!","lifetimeInMinutes":60,"isUsableOnce":true,
                     "createdDateTime":"2025-06-01T12:00:00Z","isUsable":true,"methodUsabilityReason":"EnabledByPolicy"}
                    """),
            };
        });
        var tap = new TapService(new RestClient(new FakeTokens(), new HttpClient(handler)));
        var user = new TrackedUser("u-1", "adele@contoso.com", "Adele");

        var result = Assert.Single(await tap.IssueAsync([user], new TapRequest(null, 60, false), Ct));

        Assert.True(result.Success);
        Assert.Equal("S3cret!", result.Code);
        Assert.Contains("one-time", result.Detail);
        Assert.Equal(
            ["GET /v1.0/users/u-1/authentication/temporaryAccessPassMethods",
             "DELETE /v1.0/users/u-1/authentication/temporaryAccessPassMethods/old-1",
             "POST /v1.0/users/u-1/authentication/temporaryAccessPassMethods"],
            calls);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tap.IssueAsync([user], new TapRequest(null, 5, false), Ct));
    }

    [Fact]
    public async Task ConsentService_LoadListsAdminConsentOnlyAndResolvesAppRoles()
    {
        var queries = new List<string>();
        var handler = new FakeHandler(req =>
        {
            queries.Add(Uri.UnescapeDataString(req.RequestUri!.PathAndQuery));
            return req.RequestUri.AbsolutePath switch
            {
                var p when p.Contains("appId='app-1'") => Json(HttpStatusCode.OK, """{"id":"client-1","appId":"app-1","displayName":"CLI"}"""),
                var p when p.Contains("appId=") => Json(HttpStatusCode.NotFound, """{"error":{"code":"Request_ResourceNotFound","message":"gone"}}"""),
                "/v1.0/oauth2PermissionGrants" => Json(HttpStatusCode.OK,
                    """{"value":[{"id":"g-1","consentType":"AllPrincipals","resourceId":"graph-sp","scope":"User.Read openid"}]}"""),
                "/v1.0/servicePrincipals/client-1/appRoleAssignments" => Json(HttpStatusCode.OK, """{"value":[{"id":"a-1","resourceId":"graph-sp","appRoleId":"r-1"}]}"""),
                "/v1.0/servicePrincipals/graph-sp" => Json(HttpStatusCode.OK, GraphCatalog),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            };
        });
        var consent = new ConsentService(new RestClient(new FakeTokens(), new HttpClient(handler)));

        var rows = await consent.LoadAsync([new TrackedApp("app-1", "old name"), new TrackedApp("app-2", "Deleted")], Ct);

        Assert.Equal(
            ["CLI|Delegated|openid|g-1", "CLI|Delegated|User.Read|g-1", "CLI|Application|User.Read.All|a-1"],
            rows.Where(r => r.Error is null).Select(r => $"{r.App.DisplayName}|{r.Kind}|{r.Permission}|{r.GrantId}"));
        Assert.All(rows.Where(r => r.Error is null), r => Assert.Equal(("client-1", "Microsoft Graph"), (r.ClientId, r.Api?.DisplayName)));
        Assert.Contains("No enterprise app", Assert.Single(rows, r => r.App.AppId == "app-2").Error);
        Assert.Contains("/v1.0/oauth2PermissionGrants?$filter=clientId eq 'client-1' and consentType eq 'AllPrincipals'", queries);
    }

    [Fact]
    public async Task ConsentService_GrantMergesScopesIntoExistingGrantAndSkipsAssignedRoles()
    {
        var calls = new List<string>();
        var handler = new FakeHandler(req =>
        {
            calls.Add($"{req.Method} {Uri.UnescapeDataString(req.RequestUri!.PathAndQuery)} {req.Content?.ReadAsStringAsync().Result}".TrimEnd());
            return (req.Method.Method, req.RequestUri.AbsolutePath) switch
            {
                ("GET", "/v1.0/oauth2PermissionGrants") => Json(HttpStatusCode.OK,
                    """{"value":[{"id":"g-1","consentType":"AllPrincipals","resourceId":"graph-sp","scope":"openid User.Read"}]}"""),
                ("GET", _) => Json(HttpStatusCode.OK, """{"value":[{"id":"a-1","resourceId":"graph-sp","appRoleId":"r-1"}]}"""),
                ("PATCH", _) => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => Json(HttpStatusCode.Created, "{}"),
            };
        });
        var consent = new ConsentService(new RestClient(new FakeTokens(), new HttpClient(handler)));
        var graph = new ServicePrincipal("graph-sp", "00000003-0000-0000-c000-000000000000", "Microsoft Graph");
        ApiPermission[] permissions =
        [
            new("s-1", "User.Read", PermissionKind.Delegated, ""), new("s-2", "Policy.Read.All", PermissionKind.Delegated, ""),
            new("r-1", "User.Read.All", PermissionKind.Application, ""), new("r-2", "Policy.Read.All", PermissionKind.Application, ""),
        ];

        var results = await consent.GrantAsync([new ServicePrincipal("client-1", "app-1", "CLI")], new ApiCatalog(graph, permissions), permissions, Ct);

        Assert.Equal(["Granted", "AlreadyGranted", "Granted"], results.Select(r => r.Status));
        Assert.Contains("GET /v1.0/oauth2PermissionGrants?$filter=clientId eq 'client-1' and consentType eq 'AllPrincipals' and resourceId eq 'graph-sp'", calls);
        Assert.Contains("""PATCH /v1.0/oauth2PermissionGrants/g-1 {"scope":"openid User.Read Policy.Read.All"}""", calls);
        Assert.Single(calls, c => c.StartsWith("POST", StringComparison.Ordinal));
        Assert.Contains("""POST /v1.0/servicePrincipals/graph-sp/appRoleAssignedTo {"principalId":"client-1","resourceId":"graph-sp","appRoleId":"r-2"}""", calls);
    }

    [Fact]
    public async Task ConsentService_RevokeKeepsOtherScopesAndDeletesEmptiedGrants()
    {
        var calls = new List<string>();
        var handler = new FakeHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.AbsolutePath} {req.Content?.ReadAsStringAsync().Result}".TrimEnd());
            return (req.Method.Method, req.RequestUri.AbsolutePath) switch
            {
                // g-1 gained offline_access since the last refresh: it must be kept.
                ("GET", "/v1.0/oauth2PermissionGrants/g-1") => Json(HttpStatusCode.OK, """{"id":"g-1","scope":"openid Policy.Read.All offline_access"}"""),
                ("GET", "/v1.0/oauth2PermissionGrants/g-2") => Json(HttpStatusCode.OK, """{"id":"g-2","scope":"User.Read"}"""),
                ("DELETE", var p) when p.Contains("appRoleAssignments") => Json(HttpStatusCode.NotFound, """{"error":{"code":"NotFound","message":"gone"}}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            };
        });
        var consent = new ConsentService(new RestClient(new FakeTokens(), new HttpClient(handler)));
        var app = new TrackedApp("app-1", "CLI");
        ConsentRow Row(PermissionKind kind, string permission, string grant)
            => new() { App = app, ClientId = "client-1", Kind = kind, Permission = permission, GrantId = grant };

        var results = await consent.RevokeAsync(
            [Row(PermissionKind.Delegated, "Policy.Read.All", "g-1"), Row(PermissionKind.Delegated, "User.Read", "g-2"), Row(PermissionKind.Application, "User.Read.All", "a-1")], Ct);

        Assert.All(results, r => Assert.True(r.Success));
        Assert.Contains("""PATCH /v1.0/oauth2PermissionGrants/g-1 {"scope":"openid offline_access"}""", calls);
        Assert.Contains("DELETE /v1.0/oauth2PermissionGrants/g-2", calls);
        Assert.Contains("DELETE /v1.0/servicePrincipals/client-1/appRoleAssignments/a-1", calls);
    }

    [Fact]
    public async Task ConsentService_SearchSendsConsistencyLevelOnlyForAdvancedQueries()
    {
        var calls = new List<(string Path, string Query, bool Eventual)>();
        var handler = new FakeHandler(req =>
        {
            var eventual = req.Headers.TryGetValues("ConsistencyLevel", out var v) && v.Single() == "eventual";
            calls.Add((req.RequestUri!.AbsolutePath, Uri.UnescapeDataString(req.RequestUri.Query), eventual));
            return req.RequestUri.AbsolutePath == "/v1.0/organization"
                ? Json(HttpStatusCode.OK, """{"value":[{"id":"tenant-1"}]}""")
                : Json(HttpStatusCode.OK, """{"value":[{"id":"sp-2","appId":"app-2","displayName":"Contoso Sync"},{"id":"sp-1","appId":"app-1","displayName":"Contoso HR"}]}""");
        });
        var consent = new ConsentService(new RestClient(new FakeTokens(), new HttpClient(handler)));

        var found = await consent.SearchAsync("contoso hr", tenantOnly: true, Ct);

        Assert.Equal(["Contoso HR", "Contoso Sync"], found.Select(s => s.DisplayName));
        Assert.Equal(("/v1.0/organization", false), (calls[0].Path, calls[0].Eventual));
        Assert.True(calls[1].Eventual);
        Assert.Contains("$search=\"displayName:contoso\" AND \"displayName:hr\"", calls[1].Query);
        Assert.Contains("$filter=appOwnerOrganizationId eq tenant-1", calls[1].Query);
    }

    private const string GraphCatalog = """
        {"id":"graph-sp","appId":"00000003-0000-0000-c000-000000000000","displayName":"Microsoft Graph",
         "oauth2PermissionScopes":[{"id":"s-1","value":"User.Read","adminConsentDisplayName":"Sign in","isEnabled":true}],
         "appRoles":[{"id":"r-1","value":"User.Read.All","displayName":"Read users","allowedMemberTypes":["Application"],"isEnabled":true}]}
        """;

    [Fact]
    public void SemVersion_FollowsSemVerPrecedence()
    {
        string[] ascending = ["0.9.9", "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11",
            "1.0.0-rc.1", "1.0.0", "1.0.1", "1.10.0", "10.0.0"];
        var versions = ascending.Select(s => SemVersion.TryParse(s, out var v) ? v : throw new FormatException(s)).ToArray();
        Assert.All(versions.Zip(versions.Skip(1)), p => Assert.True(p.First < p.Second, $"{p.First} < {p.Second}"));

        Assert.True(SemVersion.TryParse("1.2.3+abc.5", out var withBuild) && withBuild == new SemVersion(1, 2, 3));
        Assert.All(["v1.2.3", "1.2", "01.2.3", "1.2.3-", "1.2.3-01", ""], s => Assert.False(SemVersion.TryParse(s, out _), s));
        Assert.True(SemVersion.TryParseTag("v0.2.0", out var tagged) && tagged == new SemVersion(0, 2, 0));
        Assert.False(SemVersion.TryParseTag("0.2.0", out _));
    }

    [Fact]
    public void UpdateService_ParseRelease_TakesAssetDigestOrSha256Sums()
    {
        var hex = Convert.ToHexStringLower(SHA256.HashData("build"u8));
        var offer = UpdateService.ParseRelease(Release("v1.2.0", 42, hex), UpdateAsset);
        Assert.Equal((new SemVersion(1, 2, 0), 42L, $"{UpdateService.DownloadPrefix}v1.2.0/{UpdateAsset}", hex),
            (offer.Version, offer.Size, offer.DownloadUrl.AbsoluteUri, Convert.ToHexStringLower(offer.Sha256!)));

        var viaSums = UpdateService.ParseRelease(Release("v1.2.0", 42, sha256Hex: null, sums: true), UpdateAsset);
        Assert.Null(viaSums.Sha256);
        Assert.Equal($"{UpdateService.DownloadPrefix}v1.2.0/SHA256SUMS.txt", viaSums.SumsUrl?.AbsoluteUri);
        var sums = $"{new string('0', 64)}  accessdeck-win-arm64.exe\r\n{hex} *{UpdateAsset}\r\n";
        Assert.Equal(hex, Convert.ToHexStringLower(UpdateService.ParseSums(sums, UpdateAsset)!));
        Assert.Null(UpdateService.ParseSums(sums, "accessdeck-scripts.zip"));
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("prerelease")]
    [InlineData("tag")]
    [InlineData("asset")]
    [InlineData("host")]
    [InlineData("size")]
    [InlineData("hash")]
    public void UpdateService_ParseRelease_RejectsReleasesThatCannotBeInstalled(string defect)
    {
        var release = Release("v1.2.0", 42, new string('a', 64));
        var asset = release["assets"]![0]!;
        switch (defect)
        {
            case "draft": release["draft"] = true; break;
            case "prerelease": release["prerelease"] = true; break;
            case "tag": release["tag_name"] = "1.2.0"; break;
            case "asset": asset["name"] = "accessdeck-linux-x64"; break;
            case "host": asset["browser_download_url"] = $"https://github.com/someone/accessdeck/releases/download/v1.2.0/{UpdateAsset}"; break;
            case "size": asset["size"] = 0; break;
            case "hash": asset["digest"] = null; break;
        }
        Assert.Throws<UpdateException>(() => UpdateService.ParseRelease(release, UpdateAsset));
    }

    [Fact]
    public async Task UpdateService_Check_OffersNewerReleaseAtMostOncePerInterval()
    {
        var home = Directory.CreateTempSubdirectory("accessdeck-update").FullName;
        var now = Now;
        var latest = "v1.2.0";
        var requests = 0;
        var handler = new FakeHandler(req =>
        {
            Assert.Equal($"{UpdateService.Feed}/releases/latest", req.RequestUri!.AbsoluteUri);
            requests++;
            return Json(HttpStatusCode.OK, Release(latest, 42, new string('a', 64)).ToJsonString());
        });
        UpdateService Updater() => new("1.1.0", Path.Combine(home, UpdateAsset), home, Architecture.X64, handler, () => now);

        var first = await Updater().CheckAsync(Ct);
        Assert.Equal((UpdateCheckStatus.Available, "v1.2.0", now + UpdateService.CheckInterval), (first.Status, first.Tag, first.NextCheck));
        now += TimeSpan.FromHours(1);
        Assert.Equal("v1.2.0", (await Updater().CheckAsync(Ct)).Tag);
        Assert.Equal(1, requests);

        now += UpdateService.CheckInterval;
        latest = "v1.1.0";
        Assert.Equal(UpdateCheckStatus.UpToDate, (await Updater().CheckAsync(Ct)).Status);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task UpdateService_Check_RateLimitPostponesNextCheck()
    {
        var home = Directory.CreateTempSubdirectory("accessdeck-update").FullName;
        var reset = Now.AddHours(10);
        var handler = new FakeHandler(_ =>
        {
            var resp = Json(HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded"}""");
            resp.Headers.Add("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            return resp;
        });

        var result = await new UpdateService("1.1.0", Path.Combine(home, UpdateAsset), home, Architecture.X64, handler, () => Now).CheckAsync(Ct);

        Assert.Equal((UpdateCheckStatus.Failed, reset), (result.Status, result.NextCheck));
        Assert.Contains("403", result.Error);
    }

    [Fact]
    public async Task UpdateService_Prepare_VerifiesDownloadAndSwapsExeKeepingBackup()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Version resources and Mark-of-the-Web are Windows-only.");
        var install = new UpdateInstall();
        File.WriteAllText(install.Exe + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

        var restart = await install.Updater.PrepareAsync(install.Tag, Ct);

        Assert.Equal(install.Payload, File.ReadAllBytes(install.Exe));
        Assert.False(File.Exists(install.Exe + ":Zone.Identifier"));
        Assert.Equal((install.Exe, "0.0.1", install.Tag[1..]), (restart.ExePath, restart.FromVersion, restart.ToVersion));
        Assert.Equal("old build", File.ReadAllText(restart.BackupPath!));
        Assert.Equal([UpdateAsset, Path.GetFileName(restart.BackupPath)!], install.Files());
    }

    [Fact]
    public async Task UpdateService_Prepare_RejectsHashMismatchLeavingExeUntouched()
    {
        var install = new UpdateInstall(sha256Hex: new string('0', 64));

        var ex = await Assert.ThrowsAsync<UpdateException>(() => install.Updater.PrepareAsync(install.Tag, Ct));

        Assert.Contains("SHA-256", ex.Message);
        Assert.Equal("old build", File.ReadAllText(install.Exe));
        Assert.Equal([UpdateAsset], install.Files());
    }

    [Fact]
    public async Task UpdateService_Prepare_DoesNotDownloadWhatAnotherWindowInstalled()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Version resources are Windows-only.");
        var install = new UpdateInstall();
        File.WriteAllBytes(install.Exe, install.Payload);

        var restart = await install.Updater.PrepareAsync(install.Tag, Ct);

        Assert.Equal(install.Tag[1..], restart.ToVersion);
        Assert.Null(restart.BackupPath);
        Assert.DoesNotContain(install.Requests, r => r.EndsWith(UpdateAsset, StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateService_Prepare_RefusesWhileAnotherWindowUpdates()
    {
        var install = new UpdateInstall();
        using var held = UpdateService.TryLock(install.Exe);

        var ex = await Assert.ThrowsAsync<UpdateException>(() => install.Updater.PrepareAsync(install.Tag, Ct));

        Assert.Contains("Another AccessDeck", ex.Message);
        Assert.Equal("old build", File.ReadAllText(install.Exe));
    }

    [Fact]
    public void UpdateService_Cleanup_DeletesOnlyItsOwnPreviousBuilds()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Version resources are Windows-only.");
        var install = new UpdateInstall();
        var build = typeof(UpdateService).Assembly.Location;
        File.Copy(build, install.Exe + ".0.0.9.old");
        File.Copy(build, install.Exe + ".new");
        File.Copy(build, Path.Combine(install.Dir, "other.exe.0.0.9.old"));
        File.WriteAllText(install.Exe + ".notes.old", "not an AccessDeck build");

        using (UpdateService.TryLock(install.Exe)) Assert.Empty(install.Updater.Cleanup());
        Assert.Equal([$"{UpdateAsset}.0.0.9.old", $"{UpdateAsset}.new"], install.Updater.Cleanup().Order(StringComparer.Ordinal));
        Assert.Equal([UpdateAsset, $"{UpdateAsset}.notes.old", "other.exe.0.0.9.old"], install.Files());
    }

    private const string UpdateAsset = "accessdeck-win-x64.exe";

    /// <summary>A GitHub release object with <see cref="UpdateAsset"/> (and optionally SHA256SUMS.txt).</summary>
    private static JsonObject Release(string tag, long size, string? sha256Hex, bool sums = false)
    {
        var assets = new JsonArray
        {
            new JsonObject
            {
                ["name"] = UpdateAsset, ["state"] = "uploaded", ["size"] = size,
                ["digest"] = sha256Hex is null ? null : "sha256:" + sha256Hex,
                ["browser_download_url"] = $"{UpdateService.DownloadPrefix}{tag}/{UpdateAsset}",
            },
        };
        if (sums) assets.Add(new JsonObject { ["name"] = "SHA256SUMS.txt", ["state"] = "uploaded", ["size"] = 200, ["browser_download_url"] = $"{UpdateService.DownloadPrefix}{tag}/SHA256SUMS.txt" });
        return new JsonObject
        {
            ["tag_name"] = tag, ["draft"] = false, ["prerelease"] = false,
            ["html_url"] = $"{UpdateService.RepositoryUrl}/releases/tag/{tag}", ["assets"] = assets,
        };
    }

    /// <summary>
    /// An installation (in a folder with a space) running v0.0.1 from a placeholder exe, and GitHub serving the AccessDeck
    /// build under test as the release <see cref="Tag"/> of its version.
    /// </summary>
    private sealed class UpdateInstall
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("accessdeck install ").FullName;
        public string Exe => Path.Combine(Dir, UpdateAsset);
        public byte[] Payload { get; } = File.ReadAllBytes(typeof(UpdateService).Assembly.Location);
        public string Tag { get; } = "v" + (UpdateService.ReadVersion(typeof(UpdateService).Assembly.Location)?.ToString() ?? Options.AppVersion);
        public List<string> Requests { get; } = [];
        public UpdateService Updater { get; }

        public UpdateInstall(string? sha256Hex = null)
        {
            File.WriteAllText(Exe, "old build");
            var hex = sha256Hex ?? Convert.ToHexStringLower(SHA256.HashData(Payload));
            Updater = new UpdateService("0.0.1", Exe, Dir, Architecture.X64, new FakeHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                Requests.Add(url);
                if (url == $"{UpdateService.Feed}/releases/tags/{Tag}") return Json(HttpStatusCode.OK, Release(Tag, Payload.Length, hex).ToJsonString());
                if (url == $"{UpdateService.DownloadPrefix}{Tag}/{UpdateAsset}") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }), () => Now);
        }

        public string[] Files() => [.. Directory.GetFiles(Dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, TimeSpan? retryAfter = null)
    {
        var resp = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (retryAfter is { } r) resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(r);
        return resp;
    }

    private sealed class FakeTokens : ITokenProvider
    {
        public List<string> Claims { get; } = [];

        public Task<string> GetTokenAsync(Api api, string[]? scopes, string? claims, CancellationToken ct)
        {
            if (claims is not null) lock (Claims) Claims.Add(claims);
            return Task.FromResult("token");
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (this) return Task.FromResult(respond(request));
        }
    }
}
