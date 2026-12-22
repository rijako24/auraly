using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

public sealed partial class SqlAccountingPostingProcessor
{
    private static async Task<IReadOnlyList<ManualLineSpec>?> LoadReturnWithholdingLinesAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source, Guid originalId,
        string originalType, Guid? partyId, bool purchase, decimal expected, CancellationToken token)
    {
        if (expected == 0) return [];
        await using var command = new SqlCommand("""
            SELECT account.AccountId,retention.Amount,retention.TaxableBase,retention.Name
            FROM dbo.DocumentWithholdingSnapshots snapshot
            JOIN dbo.DocumentWithholdingLines retention ON retention.DocumentId=snapshot.DocumentId
              AND retention.DocumentType=snapshot.DocumentType
            LEFT JOIN dbo.AccountingPostingJobs original ON original.SourceDocumentId=@OriginalId
              AND original.SourceDocumentType=@OriginalType AND original.BusinessId=@Business AND original.TenantId=@Tenant
              AND original.Status=N'Posted'
            OUTER APPLY (
              SELECT TRY_CONVERT(uniqueidentifier,used.AccountId) AccountId
              FROM OPENJSON(original.ResolvedAccountMappingsJson) WITH(Category nvarchar(128),AccountId nvarchar(36)) used
              WHERE used.Category=(SELECT mapping.Category FROM dbo.AccountingSourceCategoryMappings mapping
                JOIN dbo.AccountingConfigurationProfiles profile ON profile.ProfileCode=mapping.ProfileCode
                WHERE profile.IsDefault=1 AND profile.IsActive=1 AND mapping.SourceType=@SourceKind AND mapping.SourceCode=retention.Kind)
            ) historicalMapping
            LEFT JOIN dbo.AccountingAccounts account ON account.AccountId=COALESCE(retention.AccountId,historicalMapping.AccountId)
              AND account.TenantId=@Tenant AND account.IsActive=1 AND account.AllowsPosting=1
              AND EXISTS(SELECT 1 FROM dbo.AccountingEntries entry
                JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId AND line.AccountId=account.AccountId
                WHERE entry.SourceDocumentId=@OriginalId AND entry.SourceDocumentType=@OriginalType
                  AND entry.BusinessId=@Business AND entry.TenantId=@Tenant
                  AND ((@Purchase=1 AND line.Credit>0) OR (@Purchase=0 AND line.Debit>0)))
            WHERE snapshot.DocumentId=@Document AND snapshot.DocumentType=@DocumentType AND snapshot.BusinessId=@Business
            ORDER BY retention.LineNumber;
            """, connection, transaction);
        command.Parameters.AddWithValue("@OriginalId", originalId);
        command.Parameters.AddWithValue("@OriginalType", originalType);
        command.Parameters.AddWithValue("@Business", source.BusinessId);
        command.Parameters.AddWithValue("@Tenant", source.TenantId);
        command.Parameters.AddWithValue("@Document", source.DocumentId);
        command.Parameters.AddWithValue("@DocumentType", source.DocumentType);
        command.Parameters.AddWithValue("@Purchase", purchase);
        command.Parameters.AddWithValue("@SourceKind", purchase ? "PurchaseWithholdingKind" : "SaleWithholdingKind");
        var lines = new List<ManualLineSpec>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            if (reader.IsDBNull(0)) return null;
            var amount = reader.GetDecimal(1);
            lines.Add(new(reader.GetGuid(0), purchase ? amount : 0, purchase ? 0 : amount, partyId, null,
                $"Reversión de {reader.GetString(3)}", BaseAmount: reader.GetDecimal(2)));
        }
        return lines.Sum(line => line.Debit + line.Credit) == expected ? lines : null;
    }
}
