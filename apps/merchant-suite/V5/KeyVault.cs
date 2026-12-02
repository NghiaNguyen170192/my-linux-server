using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

namespace NQTN.Fundraising.MerchantSuite.V5;

/// <summary>Builds the Key Vault client for <c>KeyVaultUri</c>.</summary>
public static class KeyVault
{
    private static readonly string[] AzureVaultDomains =
        { ".vault.azure.net", ".vault.azure.cn", ".vault.usgovcloudapi.net", ".vault.microsoftazure.de" };

    /// <summary>
    /// Authenticates with <see cref="DefaultAzureCredential"/>: the managed identity in Azure, or the AZURE_TENANT_ID /
    /// AZURE_CLIENT_ID / AZURE_CLIENT_SECRET / AZURE_AUTHORITY_HOST variables locally (an emulator's fake login).
    /// A vault outside the Azure vault domains (a local emulator) cannot pass the SDK's check that the auth challenge
    /// names the vault's own domain, so the check (and MSAL instance discovery) is turned off for it only.
    /// <paramref name="caCertificatePath"/> (local emulators only) is a PEM / DER CA that the vault and token calls
    /// trust in addition to the machine's roots, so a self-signed emulator works without changing the machine trust.
    /// </summary>
    public static SecretClient CreateClient(Uri vaultUri, string? caCertificatePath = null)
    {
        var transport = string.IsNullOrWhiteSpace(caCertificatePath)
            ? null
            : new HttpClientTransport(TrustingHandler(X509Certificate2.CreateFromPem(File.ReadAllText(Environment.ExpandEnvironmentVariables(caCertificatePath)))));

        var emulator = !IsAzureVault(vaultUri);
        // an emulator's login has no instance discovery endpoint: MSAL would wait out two 100 s timeouts
        var credentialOptions = new DefaultAzureCredentialOptions { DisableInstanceDiscovery = emulator };
        var vaultOptions = new SecretClientOptions { DisableChallengeResourceVerification = emulator };
        if (transport != null)
        {
            credentialOptions.Transport = transport;
            vaultOptions.Transport = transport;
        }
        return new SecretClient(vaultUri, new DefaultAzureCredential(credentialOptions), vaultOptions);
    }

    internal static bool IsAzureVault(Uri vaultUri) =>
        AzureVaultDomains.Any(d => vaultUri.Host.EndsWith(d, StringComparison.OrdinalIgnoreCase));

    /// <summary>Accepts certificates that chain to the machine roots or to <paramref name="ca"/>; host names are still checked.</summary>
    internal static HttpClientHandler TrustingHandler(X509Certificate2 ca) => new()
    {
        ServerCertificateCustomValidationCallback = (_, cert, chain, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            if (cert == null || errors != SslPolicyErrors.RemoteCertificateChainErrors) return false;
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.CustomTrustStore.Add(ca);
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (chain != null)
                foreach (var e in chain.ChainElements.Skip(1)) custom.ChainPolicy.ExtraStore.Add(e.Certificate);
            return custom.Build(cert);
        },
    };
}
