using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.PowerPlatform.Dataverse.Client;
using NQTN.Fundraising.MerchantSuite;
using NQTN.Fundraising.MerchantSuite.Cards;
using NQTN.Fundraising.MerchantSuite.Dataverse;
using NQTN.Fundraising.MerchantSuite.Payments;
using NQTN.Fundraising.MerchantSuite.V5;

var host = new HostBuilder()
    .ConfigureFunctionsWebApplication()
    .ConfigureServices((context, services) =>
    {
        var config = context.Configuration;
        services.AddApplicationInsightsTelemetryWorkerService();
        services.ConfigureFunctionsApplicationInsights();

        var options = config.GetSection("MerchantSuite").Get<MerchantSuiteOptions>() ?? new MerchantSuiteOptions();
        services.AddSingleton(options);

        // one Dataverse connection and one Key Vault client for the app's lifetime
        // opened on first use: token deletion and the IP check work without Dataverse. PublicationOnly does not cache
        // a failed connection (Dataverse down, sign-in abandoned): the next call tries again.
        services.AddSingleton(_ => new Lazy<IOrganizationServiceAsync2>(
            () => ConnectDataverse(config["DataverseConnectionString"]), LazyThreadSafetyMode.PublicationOnly));
        // Merchant Suite API credentials: the field-secured columns of the Merchant Suite account record, unless a
        // Key Vault is configured
        var keyVaultUri = config["KeyVaultUri"];
        if (string.IsNullOrWhiteSpace(keyVaultUri))
        {
            services.AddSingleton<ICredentialStore, DataverseCredentialStore>();
        }
        else
        {
            services.AddSingleton(_ => KeyVault.CreateClient(new Uri(keyVaultUri), config["KeyVaultCaCertificate"]));
            services.AddSingleton<ICredentialStore, KeyVaultCredentialStore>();
        }

        services.AddHttpClient<IMerchantSuiteApi, MerchantSuiteApi>(c =>
        {
            c.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
            c.Timeout = TimeSpan.FromSeconds(100);
        });

        services.AddSingleton<IFundraisingData, DataverseFundraisingData>();
        services.AddSingleton<PaymentService>();
        services.AddSingleton<CardService>();
        services.AddSingleton(TimeProvider.System);
    })
    .Build();

host.Run();

static IOrganizationServiceAsync2 ConnectDataverse(string? connectionString)
{
    var client = new ServiceClient(connectionString);
    // ServiceClient reports most connection failures through IsReady / LastError instead of throwing
    if (!client.IsReady) throw new InvalidOperationException($"Could not connect to Dataverse: {client.LastError}", client.LastException);
    return client;
}
