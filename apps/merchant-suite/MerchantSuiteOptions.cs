namespace NQTN.Fundraising.MerchantSuite;

/// <summary>App settings under MerchantSuite__*.</summary>
public sealed class MerchantSuiteOptions
{
    /// <summary>Merchant Suite REST API v5 (UAT and production share the host; test mode is per transaction).</summary>
    public string BaseUrl { get; set; } = "https://www.merchantsuite.com/rest/v5";

    /// <summary>Where the card form's api.js / api.css are served from.</summary>
    public string ClientScriptBaseUrl { get; set; } = "https://www.merchantsuite.com/rest/clientscripts";

    /// <summary>
    /// Send every payment and refund in test mode, whatever the payment processor's test mode says (the behaviour
    /// of the original integration). Set to false in production to use the processor's setting.
    /// </summary>
    public bool ForceTestMode { get; set; } = true;
}
