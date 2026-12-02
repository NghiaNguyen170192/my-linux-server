using Microsoft.Xrm.Sdk;
using NQTN.Fundraising.MerchantSuite.Dataverse;
using NQTN.Fundraising.MerchantSuite.V5;

namespace NQTN.Fundraising.MerchantSuite.Cards;

/// <summary>Body of GetAuthKey (add a card) and UpdateCreditCard_GetAuthKey (replace a card).</summary>
public sealed class CardRequest
{
    /// <summary>"start" returns an authkey for the card form; "complete" turns the submitted form into a token.</summary>
    public string? Step { get; init; }
    public Guid? RecordId { get; init; }
    public string? TableName { get; init; }
    public Guid? User { get; init; }
    public Guid? DonorId { get; init; }
    public string? DonorLogicalName { get; init; }
    /// <summary>The payment method being updated (update only).</summary>
    public Guid? PaymentRecordId { get; init; }
    public string? AuthKey { get; init; }
}

public sealed record CardStart(string AuthKey, string ScriptUrl, string StyleUrl);

public sealed record CardResult(bool Ok, string Message, Guid? PaymentMethodId = null);

/// <summary>
/// Card capture with the v5 JavaScript form: the function creates a token authkey (for a new token, or for the
/// token of the payment method being updated) and attaches the donor's references; the page shows Merchant
/// Suite's form, which sends the card straight to Merchant Suite; the function then processes the authkey and
/// stores the token as (or on) the payment method. The card number never passes through CRM or the function.
/// </summary>
public sealed class CardService
{
    private const int CreditCardType = 844060000;   // nqtn_paymentmethod.nqtn_type

    private readonly IFundraisingData _data;
    private readonly IMerchantSuiteApi _api;
    private readonly ICredentialStore _credentials;
    private readonly MerchantSuiteOptions _options;

    public CardService(IFundraisingData data, IMerchantSuiteApi api, ICredentialStore credentials, MerchantSuiteOptions options)
    {
        _data = data;
        _api = api;
        _credentials = credentials;
        _options = options;
    }

    public async Task<(CardStart? Start, string? Error)> StartAsync(CardRequest request, bool update, CancellationToken ct)
    {
        var (merchant, authorization, error) = await MerchantAsync(request, ct);
        if (error != null) return (null, error);

        string? token = null;
        if (update)
        {
            if (request.PaymentRecordId is not { } methodId) return (null, "PaymentRecordId is required.");
            token = (await _data.GetCardTokenAsync(methodId, ct))?.Token;
            if (token == null) return (null, "The payment method has no Merchant Suite token.");
        }

        var donorRef = await _data.ResolveDonorAsync(request.TableName, request.RecordId, request.DonorId, request.DonorLogicalName, ct);
        var donor = await _data.GetDonorAsync(donorRef, ct);
        var result = await _api.CreateTokenAuthkeyAsync(authorization!, token, new TokenDetailsRequest
        {
            Crn1 = string.IsNullOrEmpty(donor.Number) ? donorRef?.Id.ToString("D") ?? "CRM" : donor.Number,
            Crn2 = string.IsNullOrEmpty(donor.Email) ? null : donor.Email,
            EmailAddress = string.IsNullOrEmpty(donor.Email) ? null : donor.Email
        }, ct);
        if (!result.Ok || result.Value == null) return (null, result.Error?.ToString() ?? "Merchant Suite did not return an authkey.");

        var scripts = _options.ClientScriptBaseUrl.TrimEnd('/');
        return (new CardStart(result.Value, scripts + "/api.js", scripts + "/api.css"), null);
    }

    public async Task<CardResult> CompleteAsync(CardRequest request, bool update, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.AuthKey)) return new CardResult(false, "AuthKey is required.");
        if (update && request.PaymentRecordId == null) return new CardResult(false, "PaymentRecordId is required.");
        var (merchant, authorization, error) = await MerchantAsync(request, ct);
        if (error != null) return new CardResult(false, error);

        var processed = await _api.ProcessTokenAsync(authorization!, request.AuthKey, ct);
        if (!processed.Ok || processed.Value?.Value == null) return new CardResult(false, processed.Error?.ToString() ?? "Merchant Suite did not return a token.");

        var method = update ? new Entity("nqtn_paymentmethod", request.PaymentRecordId!.Value) : new Entity("nqtn_paymentmethod");
        ApplyToken(method, processed.Value);
        method["nqtn_type"] = new OptionSetValue(CreditCardType);
        method["nqtn_nfp_merchantsuiteaccount"] = new EntityReference("nqtn_nfp_merchantsuiteaccount", merchant!.Account.Id);
        if (merchant.Processor != null) method["nqtn_paymentprocessorid"] = merchant.Processor;

        if (update)
        {
            await _data.UpdateAsync(method, ct);
            return new CardResult(true, "Update Card Process is Successful.", method.Id);
        }

        var donor = await _data.ResolveDonorAsync(request.TableName, request.RecordId, request.DonorId, request.DonorLogicalName, ct);
        if (donor != null) method["nqtn_customerid"] = donor;
        method["nqtn_isreusable"] = true;
        method["nqtn_identifier"] = Guid.NewGuid().ToString("N")[..8];
        if (request.User is { } user) method["ownerid"] = new EntityReference("systemuser", user);
        var id = await _data.CreateAsync(method, ct);
        return new CardResult(true, "Add Card has been Successful.", id);
    }

    /// <summary>Card columns of a payment method from a Merchant Suite token.</summary>
    internal static void ApplyToken(Entity method, Token token)
    {
        var card = token.PaymentMethod?.Card;
        method["nqtn_authtoken"] = token.Value;
        method["nqtn_emailaddress1"] = token.EmailAddress;
        if (card == null) return;

        method["nqtn_nameonfile"] = card.Name;
        if (card.Number != null) method["nqtn_cclast4"] = card.Number;
        if (card.Expiry != null)
        {
            method["nqtn_ccexpmmyy"] = card.Expiry.ToMmYy();
            if (int.TryParse(card.Expiry.Month, out var month) && int.TryParse(card.Expiry.Year, out var year) && month is >= 1 and <= 12)
            {
                var firstOfMonth = new DateTime(2000 + year, month, 1);
                method["nqtn_expirydate"] = firstOfMonth.AddMonths(1).AddSeconds(-1);
            }
        }
        var brand = BrandCode(card.Scheme);
        if (brand != null) method["nqtn_ccbrandcode"] = new OptionSetValue(brand.Value);
        if (card.Scheme != null || card.Number != null) method["nqtn_name"] = $"{card.Scheme}-{card.Number}";
    }

    /// <summary>nqtn_ccbrandcode for a v5 card scheme.</summary>
    internal static int? BrandCode(string? scheme) => scheme switch
    {
        "Visa" => 844060000,
        "Mastercard" => 844060001,
        "Amex" => 844060004,
        "Diners" => 844060005,
        "Jcb" => 844060006,
        "ChinaUnionPay" => 844060009,
        _ => null
    };

    private async Task<(UserMerchant? Merchant, string? Authorization, string? Error)> MerchantAsync(CardRequest request, CancellationToken ct)
    {
        if (request.User is not { } user) return (null, null, "User is required.");
        var merchant = await _data.GetUserMerchantAsync(user, ct);
        if (merchant == null) return (null, null, "The user's configuration has no payment processor with a default Merchant Suite account.");
        var authorization = await _credentials.GetAuthorizationAsync(merchant.Account.Name, ct);
        return authorization == null
            ? (null, null, $"No Merchant Suite credentials are stored for '{merchant.Account.Name}'.")
            : (merchant, authorization, null);
    }
}
