using System.Text.Json;
using System.Text.Json.Serialization;

namespace NQTN.Fundraising.MerchantSuite.V5;

// Merchant Suite REST API v5 contracts (https://www.merchantsuite.com/rest/v5/swagger). Only the fields this
// integration uses; amounts are in cents; enums travel as their names ("Payment", "Internet", "Single").

public sealed record ExpiryDate(string Month, string Year)
{
    /// <summary>From "MMYY" (as stored in nqtn_ccexpmmyy); null when it is not four digits.</summary>
    public static ExpiryDate? FromMmYy(string? mmyy) =>
        mmyy is { Length: 4 } && mmyy.All(char.IsDigit) ? new ExpiryDate(mmyy[..2], mmyy[2..]) : null;

    public string ToMmYy() => Month + Year;

    /// <summary>Still valid in the given month (cards expire at the end of their month).</summary>
    public bool IsValidOn(DateTime date) =>
        int.TryParse(Month, out var m) && int.TryParse(Year, out var y) && m is >= 1 and <= 12
        && new DateTime(2000 + y, m, 1) >= new DateTime(date.Year, date.Month, 1);
}

public sealed class CardDetails
{
    public string? Number { get; init; }
    public ExpiryDate? Expiry { get; init; }
    public string? Name { get; init; }
}

/// <summary>PUT /txns/authkeys/{authkey}/txn-details</summary>
public sealed class TxnDetailsRequest
{
    public string Action { get; init; } = "Payment";
    public string Type { get; init; } = "Internet";
    public string SubType { get; init; } = "Single";
    public long Amount { get; init; }
    public string Currency { get; init; } = "AUD";
    public string Crn1 { get; init; } = "";
    public string? Crn2 { get; init; }
    public string? Crn3 { get; init; }
    public string? MerchantReference { get; init; }
    public string? EmailAddress { get; init; }
    public bool TestMode { get; init; }
    /// <summary>Server-side charges of a stored token have no cardholder present for 3D Secure.</summary>
    public bool Bypass3ds { get; init; } = true;
}

/// <summary>PUT /txns/authkeys/{authkey}/payment-method — a token, optionally with an expiry override.</summary>
public sealed class AttachPaymentMethodRequest
{
    public string Token { get; init; } = "";
    public CardDetails? Card { get; init; }
}

/// <summary>POST /txns/authkeys/{authkey}/process</summary>
public sealed class TxnProcessRequest
{
    /// <summary>Update the token's expiry when an expiry override was attached.</summary>
    public bool UpdateToken { get; init; }
}

/// <summary>POST /txns (refunds of a previous transaction).</summary>
public sealed class TxnProcessRequestTwoParty
{
    public string Action { get; init; } = "Refund";
    public string Type { get; init; } = "Internet";
    public string SubType { get; init; } = "Single";
    public long Amount { get; init; }
    public string Currency { get; init; } = "AUD";
    public string Crn1 { get; init; } = "";
    public string? Crn2 { get; init; }
    public string? Crn3 { get; init; }
    public string? EmailAddress { get; init; }
    public string? OriginalTxnNumber { get; init; }
    public bool TestMode { get; init; }
}

public sealed class TxnSearchRequest
{
    public string[]? Action { get; init; }
    public string? FromDate { get; init; }
    public string? Crn3 { get; init; }
    public string? ResponseCode { get; init; }
    public long? Amount { get; init; }
}

public sealed class TxnSearchResponse
{
    public List<Txn>? Transactions { get; init; }
}

public sealed class CreateAuthkeyResponse
{
    public string? Authkey { get; init; }
}

public sealed class ProcessTxnResponse
{
    public Txn? Txn { get; init; }
}

public sealed class Txn
{
    public string? Action { get; init; }
    public string? Type { get; init; }
    public string? SubType { get; init; }
    public string? Crn1 { get; init; }
    public string? Crn2 { get; init; }
    public string? Crn3 { get; init; }
    public string? Currency { get; init; }
    public long Amount { get; init; }
    public PaymentMethod? PaymentMethod { get; init; }
    public DateTime? ProcessedDateTime { get; init; }
    public string? SettlementDate { get; init; }
    public string? EmailAddress { get; init; }
    public string? OriginalTxnNumber { get; init; }
    /// <summary>"0" means approved.</summary>
    public string? ResponseCode { get; init; }
    public string? BankResponseCode { get; init; }
    public string? ResponseText { get; init; }
    public string? TxnNumber { get; init; }
    public string? ReceiptNumber { get; init; }
    public string? AuthoriseId { get; init; }
    public string? Rrn { get; init; }
    public bool IsTestTxn { get; init; }

    [JsonIgnore] public bool IsApproved => ResponseCode == "0";
}

public sealed class PaymentMethod
{
    public string? Token { get; init; }
    public MaskedCardDetails? Card { get; init; }
}

public sealed class MaskedCardDetails
{
    /// <summary>"123456...789"</summary>
    public string? Number { get; init; }
    public ExpiryDate? Expiry { get; init; }
    public string? Name { get; init; }
    /// <summary>Amex, Mastercard, Visa, Diners, ChinaUnionPay, Jcb, DirectEntry</summary>
    public string? Scheme { get; init; }
}

/// <summary>PUT /tokens/authkeys/{authkey}/token-details</summary>
public sealed class TokenDetailsRequest
{
    public string Crn1 { get; init; } = "";
    public string? Crn2 { get; init; }
    public string? Crn3 { get; init; }
    public string? EmailAddress { get; init; }
}

public sealed class ProcessTokenResponse
{
    public Token? Token { get; init; }
}

public sealed class Token
{
    [JsonPropertyName("token")] public string? Value { get; init; }
    public string? Crn1 { get; init; }
    public string? Crn2 { get; init; }
    public string? EmailAddress { get; init; }
    public PaymentMethod? PaymentMethod { get; init; }
}

/// <summary>Body of 400 / 401 / 500 responses.</summary>
public sealed class ApiError
{
    /// <summary>Fatal, SystemDown, InvalidFields, InvalidCredentials, NotAuthenticated, InvalidPermissions, InvalidPayload, InvalidFlow, NotFound</summary>
    public string? Code { get; init; }
    public string? Message { get; init; }
    public List<ApiSubError>? Details { get; init; }

    public override string ToString()
    {
        var text = Message ?? Code ?? "Merchant Suite error";
        if (Details is { Count: > 0 }) text += " (" + string.Join("; ", Details.Select(d => $"{d.Field}: {d.Message}")) + ")";
        return text;
    }
}

public sealed class ApiSubError
{
    public string? Code { get; init; }
    public string? Message { get; init; }
    public string? Field { get; init; }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
