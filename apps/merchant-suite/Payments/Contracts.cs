using System.Text.Json;
using System.Text.Json.Serialization;
using NQTN.Fundraising.MerchantSuite.V5;

namespace NQTN.Fundraising.MerchantSuite.Payments;

/// <summary>
/// Body of MSuiteServices_PaymentProcessing. Callers send ids; the function reads the rest from Dataverse.
/// <c>Transaction</c> / <c>Refund</c> carry the values of a record that is still being saved (the synchronous
/// plugins), since another connection cannot read it before the save commits. Older callers (the card retry
/// flow) also send the replicated v3 fields; they are ignored.
/// </summary>
public sealed class PaymentRequest
{
    /// <summary>"payment" or "refund"</summary>
    public string? Action { get; init; }
    public Guid? TransactionId { get; init; }
    public Guid? RefundId { get; init; }
    public TransactionValues? Transaction { get; init; }
    public RefundValues? Refund { get; init; }
}

public sealed class TransactionValues
{
    public string? Name { get; init; }
    public long AmountCents { get; init; }
    public Guid? CurrencyId { get; init; }
    public string? CustomerType { get; init; }
    public Guid? CustomerId { get; init; }
    public Guid? PackageId { get; init; }
    public Guid? PaymentMethodId { get; init; }
    public Guid? PaymentProcessorId { get; init; }
    public bool Recurring { get; init; }
    public string? Email { get; init; }
}

public sealed class RefundValues
{
    public string? Identifier { get; init; }
    public long AmountCents { get; init; }
    public string? CustomerType { get; init; }
    public Guid? CustomerId { get; init; }
}

/// <summary>
/// The payment result CRM reads: the envelope the v3 API returned (APIResponse + TxnResp), filled from the v5
/// response. The plugins, the transaction ribbon, the card retry flow and the response parser all read this shape,
/// so only this function knows the Merchant Suite API version. <c>MerchantSuite</c> keeps the raw v5 body.
/// </summary>
public sealed class ResultEnvelope
{
    public const int ApiSuccess = 0;
    public const int ApiFailure = 1;

    [JsonPropertyName("APIResponse")] public ApiResponse APIResponse { get; init; } = new();
    [JsonPropertyName("TxnResp")] public TxnResp? TxnResp { get; init; }
    [JsonPropertyName("MerchantSuite")] public JsonElement? MerchantSuite { get; init; }

    public static ResultEnvelope Failure(string message, string? rawBody = null) => new()
    {
        APIResponse = new ApiResponse { ResponseCode = ApiFailure, ResponseText = message },
        MerchantSuite = Raw(rawBody)
    };

    public static ResultEnvelope From(Txn txn, string? rawBody) => new()
    {
        APIResponse = new ApiResponse { ResponseCode = ApiSuccess, ResponseText = "Success" },
        TxnResp = new TxnResp
        {
            Action = txn.Action,
            Amount = txn.Amount,
            Currency = txn.Currency,
            ResponseCode = txn.ResponseCode,
            ResponseText = txn.ResponseText,
            BankResponseCode = txn.BankResponseCode,
            TxnNumber = txn.TxnNumber,
            ReceiptNumber = txn.ReceiptNumber,
            AuthoriseID = txn.AuthoriseId,
            RRN = txn.Rrn,
            ProcessedDateTime = txn.ProcessedDateTime,
            SettlementDate = txn.SettlementDate,
            Reference1 = txn.Crn1,
            Reference2 = txn.Crn2,
            Reference3 = txn.Crn3,
            IsTestTxn = txn.IsTestTxn,
            CardDetails = txn.PaymentMethod?.Card == null ? null : new EnvelopeCard
            {
                MaskedCardNumber = txn.PaymentMethod.Card.Number,
                ExpiryDate = txn.PaymentMethod.Card.Expiry?.ToMmYy(),
                CardHolderName = txn.PaymentMethod.Card.Name
            }
        },
        MerchantSuite = Raw(rawBody)
    };

    public static ResultEnvelope From(ApiError error, string? rawBody) => Failure(error.ToString(), rawBody);

    private static JsonElement? Raw(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonDocument.Parse(body).RootElement.Clone(); }
        catch (JsonException) { return JsonSerializer.SerializeToElement(body); }
    }
}

public sealed class ApiResponse
{
    [JsonPropertyName("ResponseCode")] public int ResponseCode { get; init; }
    [JsonPropertyName("ResponseText")] public string? ResponseText { get; init; }
}

public sealed class TxnResp
{
    [JsonPropertyName("Action")] public string? Action { get; init; }
    [JsonPropertyName("Amount")] public long Amount { get; init; }
    [JsonPropertyName("Currency")] public string? Currency { get; init; }
    [JsonPropertyName("ResponseCode")] public string? ResponseCode { get; init; }
    [JsonPropertyName("ResponseText")] public string? ResponseText { get; init; }
    [JsonPropertyName("BankResponseCode")] public string? BankResponseCode { get; init; }
    [JsonPropertyName("TxnNumber")] public string? TxnNumber { get; init; }
    [JsonPropertyName("ReceiptNumber")] public string? ReceiptNumber { get; init; }
    [JsonPropertyName("AuthoriseID")] public string? AuthoriseID { get; init; }
    [JsonPropertyName("RRN")] public string? RRN { get; init; }
    [JsonPropertyName("ProcessedDateTime")] public DateTime? ProcessedDateTime { get; init; }
    [JsonPropertyName("SettlementDate")] public string? SettlementDate { get; init; }
    [JsonPropertyName("Reference1")] public string? Reference1 { get; init; }
    [JsonPropertyName("Reference2")] public string? Reference2 { get; init; }
    [JsonPropertyName("Reference3")] public string? Reference3 { get; init; }
    [JsonPropertyName("IsTestTxn")] public bool IsTestTxn { get; init; }
    [JsonPropertyName("CardDetails")] public EnvelopeCard? CardDetails { get; init; }
}

public sealed class EnvelopeCard
{
    [JsonPropertyName("MaskedCardNumber")] public string? MaskedCardNumber { get; init; }
    [JsonPropertyName("ExpiryDate")] public string? ExpiryDate { get; init; }
    [JsonPropertyName("CardHolderName")] public string? CardHolderName { get; init; }
}
