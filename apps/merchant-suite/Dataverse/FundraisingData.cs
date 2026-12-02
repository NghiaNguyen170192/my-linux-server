using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using NQTN.Fundraising.MerchantSuite.V5;

namespace NQTN.Fundraising.MerchantSuite.Dataverse;

/// <summary>The transaction values a payment needs (from the caller for a record still being saved, else read).</summary>
public sealed record TransactionData
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public long AmountCents { get; init; }
    public Guid? CurrencyId { get; init; }
    public EntityReference? Customer { get; init; }
    public Guid? PackageId { get; init; }
    public Guid? PaymentMethodId { get; init; }
    public Guid? PaymentProcessorId { get; init; }
    public bool Recurring { get; init; }
    public string? Email { get; init; }
    /// <summary>Merchant Suite transaction number of a completed payment (for refunds).</summary>
    public string? TxnNumber { get; init; }
}

public sealed record Donor(string Email, string Number);
public sealed record MerchantAccount(Guid Id, string Name, string? PaymentReason);
public sealed record CardToken(string Token, string? ExpiryMmYy);
public sealed record Processor(bool TestMode, MerchantAccount? DefaultAccount);
public sealed record UserMerchant(MerchantAccount Account, EntityReference? Processor);
public sealed record MerchantCredentials(string Username, string Password);

/// <summary>Everything the function reads or writes in Dataverse.</summary>
public interface IFundraisingData
{
    Task<TransactionData?> GetTransactionAsync(Guid id, CancellationToken ct);
    Task<string?> GetCurrencyCodeAsync(Guid currencyId, CancellationToken ct);
    Task<CardToken?> GetCardTokenAsync(Guid paymentMethodId, CancellationToken ct);
    Task<MerchantAccount?> GetPackageMerchantAsync(Guid packageId, CancellationToken ct);
    Task<Processor?> GetProcessorAsync(Guid processorId, CancellationToken ct);
    Task<Donor> GetDonorAsync(EntityReference? donor, CancellationToken ct);

    /// <summary>The raw result of an approved response recorded for the transaction since <paramref name="since"/>.</summary>
    Task<string?> GetApprovedResponseAsync(Guid transactionId, DateTime since, CancellationToken ct);

    /// <summary>The donor of a card page: the account / contact itself, or the customer of a transaction / schedule.</summary>
    Task<EntityReference?> ResolveDonorAsync(string? tableName, Guid? recordId, Guid? donorId, string? donorLogicalName, CancellationToken ct);

    /// <summary>The default Merchant Suite account of the user's configuration's payment processor.</summary>
    Task<UserMerchant?> GetUserMerchantAsync(Guid userId, CancellationToken ct);

    /// <summary>The API username and password of the active Merchant Suite account with this name, or null when either is empty.</summary>
    Task<MerchantCredentials?> GetMerchantCredentialsAsync(string accountName, CancellationToken ct);

    Task<Guid> CreateAsync(Entity record, CancellationToken ct);
    Task UpdateAsync(Entity record, CancellationToken ct);
}

public sealed class DataverseFundraisingData : IFundraisingData
{
    private readonly Lazy<IOrganizationServiceAsync2> _connection;

    /// <summary>The connection opens on the first query, so functions that never read Dataverse never connect.</summary>
    public DataverseFundraisingData(Lazy<IOrganizationServiceAsync2> connection)
    {
        _connection = connection;
    }

    private IOrganizationServiceAsync2 _service => _connection.Value;

    public async Task<TransactionData?> GetTransactionAsync(Guid id, CancellationToken ct)
    {
        var t = await RetrieveAsync("nqtn_transaction", id, ct, "nqtn_name", "nqtn_amount", "transactioncurrencyid", "nqtn_customerid", "nqtn_packageid",
            "nqtn_transaction_paymentmethodid", "nqtn_paymentprocessorid", "nqtn_transaction_paymentscheduleid", "nqtn_emailaddress1", "nqtn_transactionidentifier");
        if (t == null) return null;
        return new TransactionData
        {
            Id = id,
            Name = t.GetAttributeValue<string>("nqtn_name") ?? "",
            AmountCents = (long)Math.Round((t.GetAttributeValue<Money>("nqtn_amount")?.Value ?? 0m) * 100m),
            CurrencyId = t.GetAttributeValue<EntityReference>("transactioncurrencyid")?.Id,
            Customer = t.GetAttributeValue<EntityReference>("nqtn_customerid"),
            PackageId = t.GetAttributeValue<EntityReference>("nqtn_packageid")?.Id,
            PaymentMethodId = t.GetAttributeValue<EntityReference>("nqtn_transaction_paymentmethodid")?.Id,
            PaymentProcessorId = t.GetAttributeValue<EntityReference>("nqtn_paymentprocessorid")?.Id,
            Recurring = t.GetAttributeValue<EntityReference>("nqtn_transaction_paymentscheduleid") != null,
            Email = t.GetAttributeValue<string>("nqtn_emailaddress1"),
            TxnNumber = t.GetAttributeValue<string>("nqtn_transactionidentifier")
        };
    }

    public async Task<string?> GetCurrencyCodeAsync(Guid currencyId, CancellationToken ct) =>
        (await RetrieveAsync("transactioncurrency", currencyId, ct, "isocurrencycode"))?.GetAttributeValue<string>("isocurrencycode");

    public async Task<CardToken?> GetCardTokenAsync(Guid paymentMethodId, CancellationToken ct)
    {
        var method = await RetrieveAsync("nqtn_paymentmethod", paymentMethodId, ct, "nqtn_authtoken", "nqtn_ccexpmmyy");
        var token = method?.GetAttributeValue<string>("nqtn_authtoken");
        return string.IsNullOrEmpty(token) ? null : new CardToken(token, method!.GetAttributeValue<string>("nqtn_ccexpmmyy"));
    }

    public async Task<MerchantAccount?> GetPackageMerchantAsync(Guid packageId, CancellationToken ct)
    {
        var account = (await RetrieveAsync("nqtn_package", packageId, ct, "nqtn_nfp_merchantsuiteaccount"))?.GetAttributeValue<EntityReference>("nqtn_nfp_merchantsuiteaccount");
        return account == null ? null : await GetMerchantAccountAsync(account.Id, ct);
    }

    public async Task<Processor?> GetProcessorAsync(Guid processorId, CancellationToken ct)
    {
        var p = await RetrieveAsync("nqtn_paymentprocessor", processorId, ct, "nqtn_testmode", "nqtn_nfp_defaultmerchantsuiteaccount");
        if (p == null) return null;
        var account = p.GetAttributeValue<EntityReference>("nqtn_nfp_defaultmerchantsuiteaccount");
        return new Processor(p.GetAttributeValue<bool?>("nqtn_testmode") ?? true, account == null ? null : await GetMerchantAccountAsync(account.Id, ct));
    }

    public async Task<Donor> GetDonorAsync(EntityReference? donor, CancellationToken ct)
    {
        if (donor == null) return new Donor("", "");
        var numberColumn = donor.LogicalName == "account" ? "accountnumber" : "nqtn_constituentnumber";
        var record = await RetrieveAsync(donor.LogicalName, donor.Id, ct, "emailaddress1", numberColumn);
        return new Donor(record?.GetAttributeValue<string>("emailaddress1") ?? "", record?.GetAttributeValue<string>(numberColumn) ?? "");
    }

    public async Task<string?> GetApprovedResponseAsync(Guid transactionId, DateTime since, CancellationToken ct)
    {
        var fetch = $@"<fetch top='1' no-lock='true'>
  <entity name='nqtn_response'>
    <attribute name='nqtn_response' />
    <filter>
      <condition attribute='nqtn_transactionid' operator='eq' value='{transactionId:D}' />
      <condition attribute='nqtn_invoiceidentifier' operator='not-null' />
      <condition attribute='nqtn_response_code' operator='eq' value='0' />
      <condition attribute='createdon' operator='on-or-after' value='{since:yyyy-MM-dd}' />
    </filter>
    <order attribute='createdon' descending='true' />
  </entity>
</fetch>";
        var rows = await _service.RetrieveMultipleAsync(new FetchExpression(fetch), ct);
        return rows.Entities.FirstOrDefault()?.GetAttributeValue<string>("nqtn_response");
    }

    public async Task<EntityReference?> ResolveDonorAsync(string? tableName, Guid? recordId, Guid? donorId, string? donorLogicalName, CancellationToken ct)
    {
        if (donorId.HasValue)
        {
            var type = tableName is "account" or "contact" ? tableName : donorLogicalName;
            return type is "account" or "contact" ? new EntityReference(type, donorId.Value) : null;
        }
        if (!recordId.HasValue) return null;
        if (tableName is "account" or "contact") return new EntityReference(tableName, recordId.Value);
        if (tableName is "nqtn_transaction" or "nqtn_paymentschedule")
            return (await RetrieveAsync(tableName, recordId.Value, ct, "nqtn_customerid"))?.GetAttributeValue<EntityReference>("nqtn_customerid");
        return null;
    }

    public async Task<UserMerchant?> GetUserMerchantAsync(Guid userId, CancellationToken ct)
    {
        var fetch = $@"<fetch top='1' no-lock='true'>
  <entity name='systemuser'>
    <attribute name='systemuserid' />
    <filter><condition attribute='systemuserid' operator='eq' value='{userId:D}' /></filter>
    <link-entity name='nqtn_configuration' from='nqtn_configurationid' to='nqtn_configurationid' alias='cfg'>
      <attribute name='nqtn_paymentprocessorid' />
      <link-entity name='nqtn_paymentprocessor' from='nqtn_paymentprocessorid' to='nqtn_paymentprocessorid' alias='pp'>
        <attribute name='nqtn_nfp_defaultmerchantsuiteaccount' />
      </link-entity>
    </link-entity>
  </entity>
</fetch>";
        var row = (await _service.RetrieveMultipleAsync(new FetchExpression(fetch), ct)).Entities.FirstOrDefault();
        var accountRef = row?.GetAttributeValue<AliasedValue>("pp.nqtn_nfp_defaultmerchantsuiteaccount")?.Value as EntityReference;
        if (accountRef == null) return null;
        var account = await GetMerchantAccountAsync(accountRef.Id, ct);
        return account == null ? null : new UserMerchant(account, row!.GetAttributeValue<AliasedValue>("cfg.nqtn_paymentprocessorid")?.Value as EntityReference);
    }

    public Task<Guid> CreateAsync(Entity record, CancellationToken ct) => _service.CreateAsync(record, ct);

    public Task UpdateAsync(Entity record, CancellationToken ct) => _service.UpdateAsync(record, ct);

    public async Task<MerchantCredentials?> GetMerchantCredentialsAsync(string accountName, CancellationToken ct)
    {
        // QueryExpression, not FetchXML text: the name is matched as a value, never parsed as XML
        var query = new QueryExpression("nqtn_nfp_merchantsuiteaccount")
        {
            ColumnSet = new ColumnSet("nqtn_nfp_merchantsuiteusername", "nqtn_nfp_merchantsuitepassword"),
            NoLock = true,
            TopCount = 1,
            Criteria =
            {
                Conditions =
                {
                    new ConditionExpression("nqtn_name", ConditionOperator.Equal, accountName),
                    new ConditionExpression("statecode", ConditionOperator.Equal, 0),
                }
            }
        };
        var row = (await _service.RetrieveMultipleAsync(query, ct)).Entities.FirstOrDefault();
        var username = row?.GetAttributeValue<string>("nqtn_nfp_merchantsuiteusername");
        var password = row?.GetAttributeValue<string>("nqtn_nfp_merchantsuitepassword");
        return string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) ? null : new MerchantCredentials(username, password);
    }

    private async Task<MerchantAccount?> GetMerchantAccountAsync(Guid id, CancellationToken ct)
    {
        var a = await RetrieveAsync("nqtn_nfp_merchantsuiteaccount", id, ct, "nqtn_name", "nqtn_nfp_paymentreason");
        return a == null ? null : new MerchantAccount(id, a.GetAttributeValue<string>("nqtn_name") ?? "", a.GetAttributeValue<string>("nqtn_nfp_paymentreason"));
    }

    /// <summary>The record, or null when it does not exist.</summary>
    private async Task<Entity?> RetrieveAsync(string table, Guid id, CancellationToken ct, params string[] columns)
    {
        var key = table + "id";
        var fetch = $"<fetch top='1' no-lock='true'><entity name='{table}'>"
                    + string.Concat(columns.Select(c => $"<attribute name='{c}' />"))
                    + $"<filter><condition attribute='{key}' operator='eq' value='{id:D}' /></filter></entity></fetch>";
        return (await _service.RetrieveMultipleAsync(new FetchExpression(fetch), ct)).Entities.FirstOrDefault();
    }
}
