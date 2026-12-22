using Auraly.Commerce.Taxation.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlWithholdingRuleStore
{
    internal static async Task<WithholdingCalculationSnapshot?> AllocateReturnAsync(SqlConnection connection,
        SqlTransaction transaction, Guid businessId, Guid originalId, string originalType, Guid? replaced,
        decimal untaxed, decimal vat, decimal gross, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            WITH bases AS (
              SELECT SUM(line.NetAmount) Untaxed,SUM(line.TaxAmount) Vat
              FROM dbo.GoodsReceiptLines line WHERE @Type=N'GoodsReceipt' AND line.GoodsReceiptId=@Original
              UNION ALL
              SELECT sale.UntaxedAmount,sale.TaxAmount FROM dbo.SalesDocuments sale
              WHERE @Type<>N'GoodsReceipt' AND sale.DocumentId=@Original AND sale.BusinessId=@Business
            ), returns AS (
              SELECT r.PurchaseReturnId ReturnId,N'PurchaseReturn' ReturnType,r.NetAmount Untaxed,r.TaxAmount Vat FROM dbo.PurchaseReturns r
              WHERE @Type=N'GoodsReceipt' AND r.BusinessId=@Business AND r.OriginalGoodsReceiptId=@Original
                AND (@Replaced IS NULL OR r.PurchaseReturnId<>@Replaced)
                AND NOT EXISTS(SELECT 1 FROM dbo.PurchaseReturns revision WHERE revision.ReplacesReturnId=r.PurchaseReturnId)
              UNION ALL
              SELECT r.ReturnId,N'SalesReturn',r.UntaxedAmount,r.TaxAmount FROM dbo.SalesReturns r
              WHERE @Type<>N'GoodsReceipt' AND r.BusinessId=@Business AND r.OriginalDocumentId=@Original
            )
            SELECT line.RuleId,line.RuleVersion,line.RuleCode,line.Name,line.Kind,line.BaseKind,line.TaxableBase,
              line.Rate,line.Amount,line.JurisdictionCode,line.AccountId,line.ManualLineId,
              COALESCE(basis.Untaxed,0),COALESCE(basis.Vat,0),COALESCE(prior.Untaxed,0),COALESCE(prior.Vat,0),
              COALESCE(reversed.Amount,0),COALESCE(reversed.TaxableBase,0)
            FROM dbo.DocumentWithholdingSnapshots snapshot
            JOIN dbo.DocumentWithholdingLines line ON line.DocumentId=snapshot.DocumentId AND line.DocumentType=snapshot.DocumentType
            CROSS JOIN (SELECT SUM(Untaxed) Untaxed,SUM(Vat) Vat FROM bases) basis
            CROSS JOIN (SELECT SUM(Untaxed) Untaxed,SUM(Vat) Vat FROM returns) prior
            OUTER APPLY (
              SELECT SUM(reversal.Amount) Amount,SUM(reversal.TaxableBase) TaxableBase
              FROM returns returned JOIN dbo.DocumentWithholdingLines reversal
                ON reversal.DocumentId=returned.ReturnId AND reversal.DocumentType=returned.ReturnType
              WHERE reversal.RuleCode=line.RuleCode AND reversal.Kind=line.Kind
                AND (reversal.ManualLineId=line.ManualLineId OR (reversal.ManualLineId IS NULL AND line.ManualLineId IS NULL))
            ) reversed
            WHERE snapshot.BusinessId=@Business AND snapshot.DocumentId=@Original AND snapshot.DocumentType=@Type
            ORDER BY line.LineNumber;
            """, connection, transaction);
        command.Parameters.AddWithValue("@Business", businessId);
        command.Parameters.AddWithValue("@Original", originalId);
        command.Parameters.AddWithValue("@Type", originalType);
        command.Parameters.Add("@Replaced", System.Data.SqlDbType.UniqueIdentifier).Value = (object?)replaced ?? DBNull.Value;
        var allocated = new List<WithholdingLineSnapshot>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var baseKind = reader.GetString(5);
            var useVat = baseKind == "VatAmount";
            var originalBase = reader.GetDecimal(useVat ? 13 : 12);
            var priorBase = reader.GetDecimal(useVat ? 15 : 14);
            var returnedBase = useVat ? vat : untaxed;
            if (originalBase <= 0 || returnedBase <= 0) continue;
            var before = Math.Clamp(priorBase / originalBase, 0m, 1m);
            var after = Math.Clamp((priorBase + returnedBase) / originalBase, 0m, 1m);
            decimal Portion(decimal original, decimal alreadyReversed)
            {
                var priorPortion = decimal.Round(original * before, 4, MidpointRounding.AwayFromZero);
                var current = decimal.Round(original * after, 4, MidpointRounding.AwayFromZero);
                return Math.Max(0m, Math.Min(current - priorPortion, original - alreadyReversed));
            }
            var amount = Portion(reader.GetDecimal(8), reader.GetDecimal(16));
            if (amount <= 0) continue;
            allocated.Add(new(reader.IsDBNull(0) ? Guid.Empty : reader.GetGuid(0),
                reader.IsDBNull(1) ? 0 : reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                baseKind, Portion(reader.GetDecimal(6), reader.GetDecimal(17)), reader.GetDecimal(7), amount,
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetGuid(10),
                reader.IsDBNull(11) ? null : reader.GetGuid(11)));
        }
        var withheld = allocated.Sum(line => line.Amount);
        if (withheld > gross) throw new InvalidOperationException("Las retenciones históricas superan el valor de la devolución.");
        return withheld == 0 ? null : new(gross, withheld, gross - withheld, allocated);
    }
}
