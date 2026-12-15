using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AccessDeck.Http;

public enum Api { Graph, Arm }

public sealed record ApiResponse(bool Ok, int StatusCode, JsonNode? Body, string? ErrorCode, string? ErrorMessage)
{
    public string ErrorText => $"{ErrorCode}: {ErrorMessage}";

    public static ApiResponse Failure(string code, string message) => new(false, 0, null, code, message);
}

public interface ITokenProvider
{
    /// <param name="scopes">Explicit scopes; null uses the API's default scopes.</param>
    /// <param name="claims">Claims challenge (MFA / authentication context step-up); forces a fresh token.</param>
    Task<string> GetTokenAsync(Api api, string[]? scopes, string? claims, CancellationToken ct);
}

/// <summary>
/// Graph / ARM REST client: bounded concurrency, paging (@odata.nextLink / nextLink), retries (429 always,
/// 5xx for idempotent methods, Retry-After honored up to 30s) and one automatic retry on a claims challenge.
/// </summary>
public sealed partial class RestClient(ITokenProvider tokens, HttpClient? http = null, int maxConcurrency = 16)
{
    private static readonly Dictionary<Api, string> BaseUris = new()
    {
        [Api.Graph] = "https://graph.microsoft.com",
        [Api.Arm] = "https://management.azure.com",
    };

    private readonly HttpClient _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
    private readonly SemaphoreSlim _gate = new(maxConcurrency);

    public int MaxRetries { get; init; } = 4;

    /// <summary>Raised before an interactive step-up (claims challenge), e.g. to inform the user.</summary>
    public event Action<Api>? ClaimsChallenge;

    public Task<ApiResponse> GetAsync(Api api, string uri, string[]? scopes = null, CancellationToken ct = default)
        => SendAsync(api, HttpMethod.Get, uri, null, scopes, ct);

    public async Task<ApiResponse> SendAsync(Api api, HttpMethod method, string uri, object? body = null,
        string[]? scopes = null, CancellationToken ct = default)
    {
        var response = await SendCoreAsync(api, method, uri, body, scopes, null, ct);
        if (!response.Ok && ExtractClaims(response) is { } claims)
        {
            ClaimsChallenge?.Invoke(api);
            response = await SendCoreAsync(api, method, uri, body, scopes, claims, ct);
        }
        return response;
    }

    /// <summary>GETs all pages; on success Body is a JsonArray of every item.</summary>
    public async Task<ApiResponse> GetAllAsync(Api api, string uri, string[]? scopes = null, CancellationToken ct = default)
    {
        var items = new JsonArray();
        string? next = uri;
        var last = ApiResponse.Failure("NoRequest", "No request sent");
        while (next is not null)
        {
            last = await GetAsync(api, next, scopes, ct);
            if (!last.Ok) return last;
            foreach (var item in last.Body.Items("value")) items.Add(item.DeepClone());
            // "@odata.nextLink" is a single property name, so it is read directly rather than as a dotted path.
            next = (last.Body as JsonObject)?["@odata.nextLink"]?.GetValue<string>() ?? last.Body.Str("nextLink");
        }
        return last with { Body = items };
    }

    private async Task<ApiResponse> SendCoreAsync(Api api, HttpMethod method, string uri, object? body,
        string[]? scopes, string? claims, CancellationToken ct)
    {
        var absolute = uri.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? uri : BaseUris[api] + uri;
        var payload = body is null ? null : body as string ?? JsonSerializer.Serialize(body);
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage resp;
            string text;
            await _gate.WaitAsync(ct);
            try
            {
                var token = await tokens.GetTokenAsync(api, scopes, claims, ct);
                using var msg = new HttpRequestMessage(method, absolute);
                msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                // Graph advanced queries need it; everything else stays strongly consistent (read-after-write).
                if (api == Api.Graph && (absolute.Contains("$search", StringComparison.Ordinal) || absolute.Contains("$count=true", StringComparison.Ordinal)))
                    msg.Headers.Add("ConsistencyLevel", "eventual");
                if (payload is not null) msg.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                resp = await _http.SendAsync(msg, ct);
                text = await resp.Content.ReadAsStringAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var inner = ex; while (inner.InnerException is not null) inner = inner.InnerException;
                return ApiResponse.Failure(ex is HttpRequestException or TaskCanceledException ? "RequestFailed" : "AuthenticationFailed", inner.Message);
            }
            finally { _gate.Release(); }

            using (resp)
            {
                var status = (int)resp.StatusCode;
                JsonNode? json = null;
                if (!string.IsNullOrWhiteSpace(text)) { try { json = JsonNode.Parse(text); } catch (JsonException) { } }

                var idempotent = method == HttpMethod.Get || method == HttpMethod.Put || method == HttpMethod.Delete;
                var retryable = resp.StatusCode == HttpStatusCode.TooManyRequests || (status is 500 or 502 or 503 or 504 && idempotent);
                if (retryable && attempt < MaxRetries)
                {
                    await Task.Delay(GetRetryDelay(resp, attempt), ct);
                    continue;
                }

                if (resp.IsSuccessStatusCode) return new ApiResponse(true, status, json, null, null);

                var code = json.Str("error.code") ?? $"HTTP{status}";
                var message = json.Str("error.message") ?? (string.IsNullOrWhiteSpace(text) ? resp.ReasonPhrase ?? "" : text);
                if (claims is null && GetHeaderClaims(resp) is { } headerClaims)
                {
                    // CAE / step-up challenge delivered in WWW-Authenticate; surface it through the message for ExtractClaims.
                    message += $" claims={Uri.EscapeDataString(headerClaims)}";
                }
                return new ApiResponse(false, status, json, code, message);
            }
        }
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage resp, int attempt)
    {
        var after = resp.Headers.RetryAfter;
        var seconds = after?.Delta?.TotalSeconds
                      ?? (after?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : Math.Pow(2, attempt));
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 0.5, 30));
    }

    private static string? GetHeaderClaims(HttpResponseMessage resp)
    {
        foreach (var header in resp.Headers.WwwAuthenticate)
        {
            var m = HeaderClaimsRegex().Match(header.Parameter ?? "");
            if (!m.Success) continue;
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value)); }
            catch (FormatException) { return m.Groups[1].Value; }
        }
        return null;
    }

    /// <summary>
    /// Finds a claims challenge in a failed response, e.g. PIM's "RoleAssignmentRequestAcrsValidationFailed" whose
    /// message embeds "&amp;claims=%7B%22access_token%22...", or a WWW-Authenticate claims challenge.
    /// </summary>
    internal static string? ExtractClaims(ApiResponse response)
    {
        if (response.Ok || string.IsNullOrEmpty(response.ErrorMessage)) return null;
        var m = MessageClaimsRegex().Match(response.ErrorMessage);
        if (!m.Success) return null;
        var claims = Uri.UnescapeDataString(m.Groups[1].Value);
        return claims.TrimStart().StartsWith('{') ? claims : null;
    }

    [GeneratedRegex(@"claims=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderClaimsRegex();

    [GeneratedRegex(@"claims=([^&\s""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex MessageClaimsRegex();
}
