using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using NQTN.Fundraising.MerchantSuite.Dataverse;
using NQTN.Fundraising.MerchantSuite.V5;

namespace NQTN.Fundraising.MerchantSuite.Payments;

/// <summary>
/// Payments and refunds of CRM transactions through Merchant Suite v5. Payments charge the transaction's stored
/// card token; a payment already approved (recorded in CRM, or found in Merchant Suite) is returned instead of
/// charging again.
/// </summary>
public sealed class PaymentService
{
    public const string NotConfigured = "Merchant ID/ Configuration Not present for transaction.";

    private readonly IFundraisingData _data;
    private readonly IMerchantSuiteApi _api;
    private readonly ICredentialStore _credentials;
    private readonly MerchantSuiteOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _log;

    public PaymentService(IFundraisingData data, IMerchantSuiteApi api, ICredentialStore credentials, MerchantSuiteOptions options,
        TimeProvider clock, ILogger<PaymentService> log)
    {
        _data = data;
        _api = api;
        _credentials = credentials;
        _options = options;
        _clock = clock;
        _log = log;
    }

    public Task<ResultEnvelope> ProcessAsync(PaymentRequest request, CancellationToken ct) =>
        request.Action?.ToLowerInvariant() switch
        {
            "payment" => PayAsync(request, ct),
            "refund" => RefundAsync(request, ct),
            _ => Task.FromResult(ResultEnvelope.Failure($"Unknown action '{request.Action}'."))
        };

    private async Task<ResultEnvelope> PayAsync(PaymentRequest request, CancellationToken ct)
    {
        if (request.TransactionId is not { } transactionId) return ResultEnvelope.Failure("TransactionId is required.");
        var transaction = request.Transaction != null ? FromValues(transactionId, request.Transaction) : await _data.GetTransactionAsync(transactionId, ct);
        if (transaction == null) return ResultEnvelope.Failure($"Transaction {transactionId} was not found.");

        var today = _clock.GetLocalNow().DateTime;
        var recorded = await _data.GetApprovedResponseAsync(transactionId, today.Date.AddDays(-1), ct);
        if (recorded != null)
        {
            _log.LogInformation("Transaction {Id} already has an approved response; not charging again", transactionId);
            return JsonSerializer.Deserialize<ResultEnvelope>(recorded, Json.Options) ?? ResultEnvelope.Failure("Recorded response is unreadable.", recorded);
        }

        var merchant = transaction.PackageId is { } packageId ? await _data.GetPackageMerchantAsync(packageId, ct) : null;
        var processor = transaction.PaymentProcessorId is { } processorId ? await _data.GetProcessorAsync(processorId, ct) : null;
        var card = transaction.PaymentMethodId is { } methodId ? await _data.GetCardTokenAsync(methodId, ct) : null;
        var authorization = merchant == null ? null : await _credentials.GetAuthorizationAsync(merchant.Name, ct);
        if (merchant == null || authorization == null) return ResultEnvelope.Failure(NotConfigured);
        if (card == null) return ResultEnvelope.Failure("The transaction has no card or PayPal token.");

        var donor = await _data.GetDonorAsync(transaction.Customer, ct);
        var details = new TxnDetailsRequest
        {
            Action = "Payment",
            SubType = transaction.Recurring ? "Recurring" : "Single",
            Amount = transaction.AmountCents,
            Currency = await CurrencyAsync(transaction.CurrencyId, ct),
            Crn1 = transaction.Name,
            Crn2 = NullIfEmpty(donor.Number),
            Crn3 = transactionId.ToString("D"),
            MerchantReference = merchant.PaymentReason ?? processor?.DefaultAccount?.PaymentReason,
            EmailAddress = NullIfEmpty(transaction.Email) ?? NullIfEmpty(donor.Email),
            TestMode = _options.ForceTestMode || (processor?.TestMode ?? true)
        };

        var existing = await FindApprovedAsync(authorization, details, today, ct);
        if (existing != null) return existing;

        // a stored expiry that is still valid is sent as an override, which also updates the token
        var expiry = ExpiryDate.FromMmYy(card.ExpiryMmYy);
        var paymentMethod = new AttachPaymentMethodRequest
        {
            Token = card.Token,
            Card = expiry != null && expiry.IsValidOn(today) ? new CardDetails { Expiry = expiry } : null
        };
        var result = await _api.ChargeTokenAsync(authorization, details, paymentMethod, ct);
        return result.Ok && result.Value != null ? ResultEnvelope.From(result.Value, result.Body) : ResultEnvelope.From(result.Error!, result.Body);
    }

    /// <summary>A payment Merchant Suite approved for this transaction since yesterday (an earlier attempt that timed out).</summary>
    private async Task<ResultEnvelope?> FindApprovedAsync(string authorization, TxnDetailsRequest details, DateTime today, CancellationToken ct)
    {
        var search = await _api.SearchAsync(authorization, new TxnSearchRequest
        {
            Action = new[] { "Payment" },
            Crn3 = details.Crn3,
            Amount = details.Amount,
            ResponseCode = "0",
            FromDate = today.Date.AddDays(-1).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
        }, ct);
        if (!search.Ok)
        {
            _log.LogWarning("Merchant Suite search failed: {Error}", search.Error);
            return null;
        }
        var approved = search.Value?.Transactions?
            .Where(t => t.IsApproved && t.ProcessedDateTime?.Date >= today.Date.AddDays(-1))
            .OrderByDescending(t => t.ProcessedDateTime)
            .FirstOrDefault();
        if (approved == null) return null;
        _log.LogInformation("Merchant Suite already approved {TxnNumber} for {Crn3}", approved.TxnNumber, details.Crn3);
        return ResultEnvelope.From(approved, JsonSerializer.Serialize(approved, Json.Options));
    }

    private async Task<ResultEnvelope> RefundAsync(PaymentRequest request, CancellationToken ct)
    {
        if (request.TransactionId is not { } transactionId || request.Refund == null) return ResultEnvelope.Failure("TransactionId and Refund are required.");
        var transaction = await _data.GetTransactionAsync(transactionId, ct);
        if (transaction == null) return ResultEnvelope.Failure($"Transaction {transactionId} was not found.");
        if (string.IsNullOrEmpty(transaction.TxnNumber)) return ResultEnvelope.Failure("The transaction has no Merchant Suite transaction number to refund.");

        var merchant = transaction.PackageId is { } packageId ? await _data.GetPackageMerchantAsync(packageId, ct) : null;
        var authorization = merchant == null ? null : await _credentials.GetAuthorizationAsync(merchant.Name, ct);
        if (merchant == null || authorization == null) return ResultEnvelope.Failure(NotConfigured);

        var processor = transaction.PaymentProcessorId is { } processorId ? await _data.GetProcessorAsync(processorId, ct) : null;
        var customer = request.Refund.CustomerId is { } customerId && request.Refund.CustomerType is { } type ? new EntityReference(type, customerId) : transaction.Customer;
        var donor = await _data.GetDonorAsync(customer, ct);
        var result = await _api.ProcessAsync(authorization, new TxnProcessRequestTwoParty
        {
            Action = "Refund",
            Amount = request.Refund.AmountCents,
            Currency = await CurrencyAsync(transaction.CurrencyId, ct),
            Crn1 = transaction.TxnNumber,
            Crn2 = NullIfEmpty(donor.Number),
            Crn3 = request.RefundId?.ToString("D"),
            EmailAddress = NullIfEmpty(donor.Email),
            OriginalTxnNumber = transaction.TxnNumber,
            TestMode = _options.ForceTestMode || (processor?.TestMode ?? true)
        }, ct);
        return result.Ok && result.Value != null ? ResultEnvelope.From(result.Value, result.Body) : ResultEnvelope.From(result.Error!, result.Body);
    }

    private async Task<string> CurrencyAsync(Guid? currencyId, CancellationToken ct) =>
        (currencyId is { } id ? await _data.GetCurrencyCodeAsync(id, ct) : null) ?? "AUD";

    private static TransactionData FromValues(Guid id, TransactionValues v) => new()
    {
        Id = id,
        Name = v.Name ?? "",
        AmountCents = v.AmountCents,
        CurrencyId = v.CurrencyId,
        Customer = v.CustomerId is { } c && v.CustomerType is { } t ? new EntityReference(t, c) : null,
        PackageId = v.PackageId,
        PaymentMethodId = v.PaymentMethodId,
        PaymentProcessorId = v.PaymentProcessorId,
        Recurring = v.Recurring,
        Email = v.Email
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
