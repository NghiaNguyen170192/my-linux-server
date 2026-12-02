using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace NQTN.Fundraising.MerchantSuite.V5;

/// <summary>The outcome of one Merchant Suite call: the value on success, the API error otherwise.</summary>
public sealed record ApiResult<T>(int Status, T? Value, ApiError? Error, string Body)
{
    public bool Ok => Error == null && Status is >= 200 and < 300;
}

public interface IMerchantSuiteApi
{
    /// <summary>Charges a stored token: create authkey, attach txn details, attach token, process.</summary>
    Task<ApiResult<Txn>> ChargeTokenAsync(string authorization, TxnDetailsRequest details, AttachPaymentMethodRequest paymentMethod, CancellationToken ct);

    Task<ApiResult<Txn>> ProcessAsync(string authorization, TxnProcessRequestTwoParty request, CancellationToken ct);

    Task<ApiResult<TxnSearchResponse>> SearchAsync(string authorization, TxnSearchRequest request, CancellationToken ct);

    /// <summary>Starts the card form flow: a new token, or an update of <paramref name="existingToken"/>.</summary>
    Task<ApiResult<string>> CreateTokenAuthkeyAsync(string authorization, string? existingToken, TokenDetailsRequest details, CancellationToken ct);

    Task<ApiResult<Token>> ProcessTokenAsync(string authorization, string authkey, CancellationToken ct);

    Task<ApiResult<object>> DeleteTokenAsync(string authorization, string token, CancellationToken ct);
}

public sealed class MerchantSuiteApi : IMerchantSuiteApi
{
    private readonly HttpClient _http;
    private readonly ILogger<MerchantSuiteApi> _log;

    public MerchantSuiteApi(HttpClient http, ILogger<MerchantSuiteApi> log)
    {
        _http = http;
        _log = log;
    }

    public async Task<ApiResult<Txn>> ChargeTokenAsync(string authorization, TxnDetailsRequest details, AttachPaymentMethodRequest paymentMethod, CancellationToken ct)
    {
        var created = await SendAsync<CreateAuthkeyResponse>(authorization, HttpMethod.Post, "txns/authkeys", new { }, ct);
        if (!created.Ok || string.IsNullOrEmpty(created.Value?.Authkey)) return Fail<CreateAuthkeyResponse, Txn>(created);
        var key = Uri.EscapeDataString(created.Value.Authkey);

        var withDetails = await SendAsync<object>(authorization, HttpMethod.Put, $"txns/authkeys/{key}/txn-details", details, ct);
        if (!withDetails.Ok) return Fail<object, Txn>(withDetails);

        var withToken = await SendAsync<object>(authorization, HttpMethod.Put, $"txns/authkeys/{key}/payment-method", paymentMethod, ct);
        if (!withToken.Ok) return Fail<object, Txn>(withToken);

        var processed = await SendAsync<ProcessTxnResponse>(authorization, HttpMethod.Post, $"txns/authkeys/{key}/process",
            new TxnProcessRequest { UpdateToken = paymentMethod.Card?.Expiry != null }, ct);
        return processed.Ok
            ? new ApiResult<Txn>(processed.Status, processed.Value?.Txn, null, processed.Body)
            : Fail<ProcessTxnResponse, Txn>(processed);
    }

    public Task<ApiResult<Txn>> ProcessAsync(string authorization, TxnProcessRequestTwoParty request, CancellationToken ct) =>
        SendAsync<Txn>(authorization, HttpMethod.Post, "txns", request, ct);

    public Task<ApiResult<TxnSearchResponse>> SearchAsync(string authorization, TxnSearchRequest request, CancellationToken ct) =>
        SendAsync<TxnSearchResponse>(authorization, HttpMethod.Post, "txns/search", request, ct);

    public async Task<ApiResult<string>> CreateTokenAuthkeyAsync(string authorization, string? existingToken, TokenDetailsRequest details, CancellationToken ct)
    {
        var created = await SendAsync<CreateAuthkeyResponse>(authorization, HttpMethod.Post, "tokens/authkeys",
            existingToken == null ? new { } : new { token = existingToken }, ct);
        if (!created.Ok || string.IsNullOrEmpty(created.Value?.Authkey)) return Fail<CreateAuthkeyResponse, string>(created);

        var attached = await SendAsync<object>(authorization, HttpMethod.Put, $"tokens/authkeys/{Uri.EscapeDataString(created.Value.Authkey)}/token-details", details, ct);
        return attached.Ok ? new ApiResult<string>(created.Status, created.Value.Authkey, null, created.Body) : Fail<object, string>(attached);
    }

    public async Task<ApiResult<Token>> ProcessTokenAsync(string authorization, string authkey, CancellationToken ct)
    {
        var processed = await SendAsync<ProcessTokenResponse>(authorization, HttpMethod.Post, $"tokens/authkeys/{Uri.EscapeDataString(authkey)}/process", new { }, ct);
        return processed.Ok ? new ApiResult<Token>(processed.Status, processed.Value?.Token, null, processed.Body) : Fail<ProcessTokenResponse, Token>(processed);
    }

    public Task<ApiResult<object>> DeleteTokenAsync(string authorization, string token, CancellationToken ct) =>
        SendAsync<object>(authorization, HttpMethod.Delete, $"tokens/{Uri.EscapeDataString(token)}", null, ct);

    private static ApiResult<TOut> Fail<TIn, TOut>(ApiResult<TIn> result) =>
        new(result.Status, default, result.Error ?? new ApiError { Code = "InvalidFlow", Message = "Merchant Suite returned no authkey" }, result.Body);

    private async Task<ApiResult<T>> SendAsync<T>(string authorization, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
        if (body != null) request.Content = JsonContent.Create(body, body.GetType(), options: Json.Options);

        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        _log.LogInformation("Merchant Suite {Method} {Path}: {Status}", method, path, (int)response.StatusCode);

        if (response.IsSuccessStatusCode)
        {
            var value = string.IsNullOrWhiteSpace(text) || typeof(T) == typeof(object) ? default : JsonSerializer.Deserialize<T>(text, Json.Options);
            return new ApiResult<T>((int)response.StatusCode, value, null, text);
        }

        ApiError? error = null;
        try { error = string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<ApiError>(text, Json.Options); }
        catch (JsonException) { }
        error ??= new ApiError { Code = response.StatusCode == HttpStatusCode.Unauthorized ? "NotAuthenticated" : "Fatal", Message = $"HTTP {(int)response.StatusCode}" };
        return new ApiResult<T>((int)response.StatusCode, default, error, text);
    }
}
