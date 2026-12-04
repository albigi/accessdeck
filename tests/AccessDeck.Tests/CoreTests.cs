using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AccessDeck.Auth;
using AccessDeck.Config;
using AccessDeck.Http;
using AccessDeck.Pim;
using AccessDeck.Tap;
using AccessDeck.Ui;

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
              "tenantId": "file-tenant", "auth": "browser", "azure": false, "startTab": "tap",
              "defaults": { "justification": "file", "durationHours": 4 },
              "entraRoles": [ "Global Reader" ],
              "tap": { "users": [ "adele@contoso.com" ] }
            }
            """);

        var fromFile = AppConfig.Resolve(Options.Parse(["-c", path], _ => null));
        Assert.Equal(("file-tenant", AuthMode.Browser, false, StartTab.Tap), (fromFile.TenantId, fromFile.Auth, fromFile.Azure, fromFile.StartTab));

        var cfg = AppConfig.Resolve(Options.Parse(["-c", path, "-t", "cli", "-j", "cli", "-r", "global reader", "-r", "User Administrator",
            "--tap-user", "ADELE@contoso.com", "--tap-user", "bob@contoso.com"], _ => null));
        Assert.Equal(("cli", "cli", 4.0), (cfg.TenantId, cfg.Defaults.Justification, cfg.Defaults.DurationHours));
        Assert.Equal(["Global Reader", "User Administrator"], cfg.EntraFavorites.Select(f => f.Role));
        Assert.Equal(["adele@contoso.com", "bob@contoso.com"], cfg.TapUsers.Select(u => u.UserPrincipalName));

        var bare = AppConfig.Resolve(Options.Parse(["--no-config", "-c", path], _ => null));
        Assert.Equal(("", AuthMode.Broker, null), (bare.TenantId, bare.Auth, bare.SourcePath));

        Assert.Throws<OptionsException>(() => AppConfig.Resolve(Options.Parse(["-c", Path.Combine(dir, "missing.json")], _ => null)));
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
