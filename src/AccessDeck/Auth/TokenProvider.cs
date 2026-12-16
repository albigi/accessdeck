using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using AccessDeck.Http;
using AccessDeck.Config;
using Azure.Core;
using Azure.Identity;
using Azure.Identity.Broker;

namespace AccessDeck.Auth;

public enum AuthMode { Broker, Browser, DeviceCode }

/// <summary>
/// Acquires and caches Graph and ARM tokens for the signed-in user.
/// Graph uses the "Microsoft Graph Command Line Tools" public client (the one Connect-MgGraph uses), so the
/// delegated scopes already consented for the scripts work unchanged. ARM prefers the Azure CLI session
/// (like the scripts) and falls back to an interactive sign-in with the Azure CLI public client.
/// </summary>
public sealed partial class TokenProvider : ITokenProvider
{
    public const string GraphClientId = "14d82eec-204b-4c2f-b7e8-296a70dab67e";
    public const string AzureCliClientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";

    public static readonly string[] GraphScopes = Graph(
        "RoleEligibilitySchedule.Read.Directory",
        "RoleAssignmentSchedule.ReadWrite.Directory",
        "RoleManagementPolicy.Read.Directory",
        "UserAuthenticationMethod.ReadWrite.All",
        "User.ReadBasic.All",
        "User.Read");

    public static readonly string[] ArmScopes = ["https://management.azure.com/.default"];

    /// <summary>App consent tab (requested on first use only; see Grant-AccessDeckConsent.ps1 -IncludeAppConsent).</summary>
    public static readonly string[] ConsentScopes = Graph("Application.Read.All", "DelegatedPermissionGrant.ReadWrite.All", "AppRoleAssignment.ReadWrite.All");

    private readonly string _tenantId;
    private readonly AuthMode _mode;
    private readonly string? _loginHint;
    private readonly ConcurrentDictionary<string, AccessToken> _cache = new();
    private readonly SemaphoreSlim _authLock = new(1, 1);
    private readonly TokenCredential _graph;
    private readonly AzureCliCredential _armCli;
    private readonly TokenCredential _armInteractive;
    private bool _useCli = true;

    /// <summary>Receives device-code sign-in instructions (only for <see cref="AuthMode.DeviceCode"/>).</summary>
    public Action<string> DeviceCodeSink { get; set; } = Console.WriteLine;

    public string ArmSource => _useCli ? "Azure CLI" : "interactive";

    public TokenProvider(string tenantId, AuthMode mode, string? loginHint)
    {
        _tenantId = tenantId;
        _mode = mode == AuthMode.Broker && (!OperatingSystem.IsWindows() || GetParentWindow() == IntPtr.Zero) ? AuthMode.Browser : mode;
        _loginHint = loginHint;
        _graph = CreateUserCredential(GraphClientId);
        _armInteractive = CreateUserCredential(AzureCliClientId);
        _armCli = new AzureCliCredential(new AzureCliCredentialOptions { TenantId = tenantId, ProcessTimeout = TimeSpan.FromSeconds(30) });
    }

    public static string[] Graph(params string[] scopes) => scopes.Select(s => $"https://graph.microsoft.com/{s}").ToArray();

    public async Task<string> GetTokenAsync(Api api, string[]? scopes, string? claims, CancellationToken ct)
    {
        scopes ??= api == Api.Graph ? GraphScopes : ArmScopes;
        var key = $"{api}|{string.Join(' ', scopes)}";
        if (claims is null && TryGetCached(key) is { } cached) return cached;

        await _authLock.WaitAsync(ct);
        try
        {
            if (claims is null && TryGetCached(key) is { } again) return again;
            var context = new TokenRequestContext(scopes, claims: claims, tenantId: _tenantId);
            AccessToken token;
            if (api == Api.Arm && _useCli && claims is null)
            {
                try { token = await _armCli.GetTokenAsync(context, ct); }
                catch (AuthenticationFailedException)
                {
                    // Not signed in to the Azure CLI (or az missing): continue with an interactive sign-in.
                    _useCli = false;
                    token = await GetUserTokenAsync(_armInteractive, AzureCliClientId, context, ct);
                }
            }
            else
            {
                token = api == Api.Graph
                    ? await GetUserTokenAsync(_graph, GraphClientId, context, ct)
                    : await GetUserTokenAsync(_armInteractive, AzureCliClientId, context, ct);
            }
            _cache[key] = token;
            return token.Token;
        }
        catch (AuthenticationFailedException ex) when (api == Api.Graph && IsConsentError(ex))
        {
            var names = string.Join(", ", scopes.Select(s => s[(s.LastIndexOf('/') + 1)..]));
            throw new AuthenticationFailedException(
                $"Microsoft Graph Command Line Tools needs admin consent for: {names}. An administrator (Privileged Role " +
                "Administrator or Global Administrator) can grant it by running scripts\\Grant-AccessDeckConsent.ps1 (see the README), " +
                "then restart the cockpit.", ex);
        }
        finally { _authLock.Release(); }
    }

    private static bool IsConsentError(Exception ex) =>
        ex.ToString() is var s && (s.Contains("AADSTS65001", StringComparison.Ordinal) || s.Contains("AADSTS65004", StringComparison.Ordinal) ||
            s.Contains("AADSTS90094", StringComparison.Ordinal) || s.Contains("AADSTS90095", StringComparison.Ordinal) ||
            s.Contains("consent", StringComparison.OrdinalIgnoreCase));

    /// <summary>Stops using the Azure CLI token (e.g. CLI signed in as another account) in favor of interactive sign-in.</summary>
    public void UseInteractiveArm()
    {
        _useCli = false;
        foreach (var key in _cache.Keys.Where(k => k.StartsWith($"{Api.Arm}|", StringComparison.Ordinal))) _cache.TryRemove(key, out _);
    }

    /// <summary>Reads string claims (upn, unique_name, oid, …) from a JWT access token without validating it.</summary>
    public static Dictionary<string, string> ReadClaims(string jwt)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parts = jwt.Split('.');
        if (parts.Length < 2) return result;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(payload));
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == System.Text.Json.JsonValueKind.String) result[p.Name] = p.Value.GetString()!;
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException) { }
        return result;
    }

    /// <summary>Removes persisted sign-in records so the next start prompts for an account.</summary>
    public static void SignOut()
    {
        foreach (var f in Directory.GetFiles(AppState.Directory, "auth-*.json")) File.Delete(f);
    }

    private string? TryGetCached(string key)
        => _cache.TryGetValue(key, out var t) && t.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5) ? t.Token : null;

    private async Task<AccessToken> GetUserTokenAsync(TokenCredential credential, string clientId, TokenRequestContext context, CancellationToken ct)
    {
        var recordPath = RecordPath(clientId);
        if (!File.Exists(recordPath))
        {
            // First sign-in: authenticate interactively and persist the account record for silent sign-in next time.
            AuthenticationRecord record = credential switch
            {
                InteractiveBrowserCredential ib => await ib.AuthenticateAsync(context, ct),
                DeviceCodeCredential dc => await dc.AuthenticateAsync(context, ct),
                _ => throw new InvalidOperationException("Unsupported credential"),
            };
            await using var fs = File.Create(recordPath);
            await record.SerializeAsync(fs, ct);
        }
        return await credential.GetTokenAsync(context, ct);
    }

    private string RecordPath(string clientId) => Path.Combine(AppState.Directory, $"auth-{clientId}-{_tenantId}.json");

    private TokenCredential CreateUserCredential(string clientId)
    {
        AuthenticationRecord? record = null;
        var recordPath = RecordPath(clientId);
        if (File.Exists(recordPath))
        {
            try
            {
                using var fs = File.OpenRead(recordPath);
                record = AuthenticationRecord.Deserialize(fs);
            }
            catch (Exception) { File.Delete(recordPath); }
        }
        var cache = new TokenCachePersistenceOptions { Name = "accessdeck" };

        switch (_mode)
        {
            case AuthMode.DeviceCode:
                return new DeviceCodeCredential(new DeviceCodeCredentialOptions
                {
                    TenantId = _tenantId, ClientId = clientId, AuthenticationRecord = record, TokenCachePersistenceOptions = cache,
                    DeviceCodeCallback = (info, _) => { DeviceCodeSink(info.Message); return Task.CompletedTask; },
                });
            case AuthMode.Broker:
                return new InteractiveBrowserCredential(new InteractiveBrowserCredentialBrokerOptions(GetParentWindow())
                {
                    TenantId = _tenantId, ClientId = clientId, AuthenticationRecord = record, TokenCachePersistenceOptions = cache,
                    LoginHint = record is null ? _loginHint : null,
                });
            default:
                return new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions
                {
                    TenantId = _tenantId, ClientId = clientId, AuthenticationRecord = record, TokenCachePersistenceOptions = cache,
                    LoginHint = record is null ? _loginHint : null, RedirectUri = new Uri("http://localhost"),
                });
        }
    }

    private static IntPtr GetParentWindow()
    {
        if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
        var console = GetConsoleWindow();
        var root = console == IntPtr.Zero ? IntPtr.Zero : GetAncestor(console, 3 /* GA_ROOTOWNER */);
        return root != IntPtr.Zero ? root : console;
    }

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetConsoleWindow();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetAncestor(IntPtr hwnd, uint flags);
}
