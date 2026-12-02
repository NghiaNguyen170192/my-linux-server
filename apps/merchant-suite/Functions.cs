using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using NQTN.Fundraising.MerchantSuite.Cards;
using NQTN.Fundraising.MerchantSuite.Payments;
using NQTN.Fundraising.MerchantSuite.V5;

namespace NQTN.Fundraising.MerchantSuite;

/// <summary>
/// HTTP endpoints. Names and routes are those CRM already calls (plugins, ribbon, card pages, the card retry flow
/// and the DeleteTokenReq workflow activity), so the configuration's function URLs and keys stay valid.
/// </summary>
public sealed class Functions
{
    private readonly PaymentService _payments;
    private readonly CardService _cards;
    private readonly ICredentialStore _credentials;
    private readonly IMerchantSuiteApi _api;
    private readonly ILogger<Functions> _log;

    public Functions(PaymentService payments, CardService cards, ICredentialStore credentials, IMerchantSuiteApi api, ILogger<Functions> log)
    {
        _payments = payments;
        _cards = cards;
        _credentials = credentials;
        _api = api;
        _log = log;
    }

    /// <summary>Payment or refund of a CRM transaction. Always answers 200 with the result envelope, unless the request is unreadable.</summary>
    [Function("MSuiteServices_PaymentProcessing")]
    public async Task<IActionResult> PaymentProcessing([HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req, CancellationToken ct)
    {
        var request = await ReadAsync<PaymentRequest>(req, ct);
        if (request == null) return new BadRequestObjectResult("The request body is not a payment request.");
        _log.LogInformation("{Action} for transaction {TransactionId}", request.Action, request.TransactionId);
        var result = await _payments.ProcessAsync(request, ct);
        return new JsonResult(result, Json.Options);
    }

    /// <summary>Add a card: step "start" returns the card form authkey, step "complete" creates the payment method.</summary>
    [Function("GetAuthKey")]
    public Task<IActionResult> AddCard([HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req, CancellationToken ct) => CardAsync(req, update: false, ct);

    /// <summary>Replace the card of a payment method: as GetAuthKey, for the payment method's token.</summary>
    [Function("UpdateCreditCard_GetAuthKey")]
    public Task<IActionResult> UpdateCard([HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req, CancellationToken ct) => CardAsync(req, update: true, ct);

    private async Task<IActionResult> CardAsync(HttpRequest req, bool update, CancellationToken ct)
    {
        var request = await ReadAsync<CardRequest>(req, ct);
        if (request == null) return new BadRequestObjectResult(new { error = "The request body is not a card request." });

        if (string.Equals(request.Step, "complete", StringComparison.OrdinalIgnoreCase))
        {
            var result = await _cards.CompleteAsync(request, update, ct);
            return new JsonResult(new { ok = result.Ok, message = result.Message, paymentMethodId = result.PaymentMethodId }, Json.Options);
        }

        var (start, error) = await _cards.StartAsync(request, update, ct);
        return start != null
            ? new JsonResult(new { authKey = start.AuthKey, scriptUrl = start.ScriptUrl, styleUrl = start.StyleUrl }, Json.Options)
            : new JsonResult(new { error }, Json.Options) { StatusCode = StatusCodes.Status422UnprocessableEntity };
    }

    /// <summary>Removes a card token (called by the DeleteTokenReq workflow activity with the merchant account name).</summary>
    [Function("TokenDeleteRequest")]
    public async Task<IActionResult> DeleteToken([HttpTrigger(AuthorizationLevel.Function, "get", "post")] HttpRequest req, CancellationToken ct)
    {
        string? merchant = req.Query["secretName"], token = req.Query["token"];
        if (string.IsNullOrEmpty(merchant) || string.IsNullOrEmpty(token)) return new BadRequestObjectResult("secretName and token are required.");
        var authorization = await _credentials.GetAuthorizationAsync(merchant, ct);
        if (authorization == null) return new UnprocessableEntityObjectResult($"No Merchant Suite credentials are stored for '{merchant}'.");

        var result = await _api.DeleteTokenAsync(authorization, token, ct);
        if (result.Ok) return new OkObjectResult(true);
        _log.LogWarning("Token deletion failed: {Error}", result.Error);
        return new ObjectResult(result.Error?.ToString()) { StatusCode = result.Status is >= 400 and < 500 ? StatusCodes.Status422UnprocessableEntity : StatusCodes.Status502BadGateway };
    }

    /// <summary>The app's outbound IP address, for Merchant Suite IP allow-lists.</summary>
    [Function("CheckOutbound_IPAddress")]
    public async Task<IActionResult> OutboundIp([HttpTrigger(AuthorizationLevel.Function, "get")] HttpRequest req, CancellationToken ct)
    {
        using var http = new HttpClient();
        return new OkObjectResult(await http.GetStringAsync("https://ifconfig.me/ip", ct));
    }

    /// <summary>Liveness for container probes (self-hosted). Touches nothing outside the process.</summary>
    [Function("Health")]
    public IActionResult Health([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")] HttpRequest req) =>
        new OkObjectResult("ok");

    private static async Task<T?> ReadAsync<T>(HttpRequest req, CancellationToken ct) where T : class
    {
        try { return await JsonSerializer.DeserializeAsync<T>(req.Body, Json.Options, ct); }
        catch (JsonException) { return null; }
    }
}
