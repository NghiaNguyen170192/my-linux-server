using System.Collections.Concurrent;
using System.Text;
using Azure;
using Azure.Security.KeyVault.Secrets;
using NQTN.Fundraising.MerchantSuite.Dataverse;

namespace NQTN.Fundraising.MerchantSuite.V5;

/// <summary>API credentials per Merchant Suite account.</summary>
public interface ICredentialStore
{
    /// <summary>The Authorization header value for the merchant account, or null when it has no credentials.</summary>
    Task<string?> GetAuthorizationAsync(string merchantAccount, CancellationToken ct);
}

/// <summary>Caches each account's header (or its absence) for ten minutes, so a payment run reads each account once.</summary>
public abstract class CachedCredentialStore : ICredentialStore
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (string? Value, DateTimeOffset Until)> _cache = new(StringComparer.OrdinalIgnoreCase);

    protected CachedCredentialStore(TimeProvider clock) => _clock = clock;

    public async Task<string?> GetAuthorizationAsync(string merchantAccount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(merchantAccount)) return null;
        if (_cache.TryGetValue(merchantAccount, out var hit) && hit.Until > _clock.GetUtcNow()) return hit.Value;

        var value = await ReadAsync(merchantAccount, ct);
        _cache[merchantAccount] = (value, _clock.GetUtcNow() + CacheFor);
        return value;
    }

    /// <summary>The header for the account, or null when it has no credentials.</summary>
    protected abstract Task<string?> ReadAsync(string merchantAccount, CancellationToken ct);
}

/// <summary>
/// The default: the field-secured API username and password on the Merchant Suite account record
/// (<c>nqtn_nfp_merchantsuiteaccount</c>, matched on <c>nqtn_name</c> = merchant number). Only users and app users with
/// the field security profile (and system administrators) can read them, unlike an environment variable.
/// </summary>
public sealed class DataverseCredentialStore : CachedCredentialStore
{
    private readonly IFundraisingData _data;

    public DataverseCredentialStore(IFundraisingData data, TimeProvider clock) : base(clock) => _data = data;

    protected override async Task<string?> ReadAsync(string merchantAccount, CancellationToken ct)
    {
        var credentials = await _data.GetMerchantCredentialsAsync(merchantAccount, ct);
        return credentials == null ? null : ToHeader(credentials.Username, merchantAccount, credentials.Password);
    }

    /// <summary>Merchant Suite's Basic credentials: base64("apiUsername|merchantNumber:password").</summary>
    internal static string ToHeader(string username, string merchantNumber, string password) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username.Trim()}|{merchantNumber.Trim()}:{password}"));
}

/// <summary>
/// Optional (set <c>KeyVaultUri</c>): a Key Vault secret named after the Merchant Suite account holding the Basic
/// credentials base64("apiUsername|merchantNumber:password"), with or without the "Basic " prefix.
/// </summary>
public sealed class KeyVaultCredentialStore : CachedCredentialStore
{
    private readonly SecretClient _vault;

    public KeyVaultCredentialStore(SecretClient vault, TimeProvider clock) : base(clock) => _vault = vault;

    protected override async Task<string?> ReadAsync(string merchantAccount, CancellationToken ct)
    {
        try
        {
            return ToHeader((await _vault.GetSecretAsync(merchantAccount, cancellationToken: ct)).Value.Value);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }

    internal static string? ToHeader(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return null;
        secret = secret.Trim();
        return secret.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) ? secret : "Basic " + secret;
    }
}
