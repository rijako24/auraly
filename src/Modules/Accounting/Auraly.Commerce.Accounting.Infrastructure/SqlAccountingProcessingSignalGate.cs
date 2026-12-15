using Auraly.Commerce.Accounting.Application;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

public sealed class SqlAccountingProcessingSignalGate(
    AccountingSqlConnectionFactory connections) : IAccountingProcessingSignalGate
{
    public async Task<IReadOnlyList<AccountingPendingWork>> ListPendingWorkAsync(
        Guid businessId,
        Guid documentId,
        string documentType,
        CancellationToken cancellationToken = default,
        bool includeDependencies = true)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        const string dependencies = """
                OR
                (
                  @DocumentType=N'DispatchCashDifference'
                  AND EXISTS(
                    SELECT 1 FROM dispatch.Closures closure
                    CROSS APPLY dispatch.SettlementDocuments(closure.DispatchId,@BusinessId) dependency
                    WHERE closure.DispatchSettlementId=@DocumentId AND closure.BusinessId=@BusinessId
                      AND job.SourceDocumentType=dependency.DocumentType AND job.SourceDocumentId=dependency.DocumentId)
                )
                OR
                (
                  @DocumentType IN(N'SalesInvoice',N'SalesReceipt')
                  AND job.SourceDocumentType=N'Expense'
                  AND EXISTS(SELECT 1 FROM dbo.Expenses e WHERE e.BusinessId=@BusinessId
                    AND e.SourceInvoiceId=@DocumentId AND e.ExpenseId=job.SourceDocumentId)
                )
                OR
                (
                  @DocumentType IN(N'GoodsReceipt',N'GoodsReceiptCostRevision')
                  AND job.SourceDocumentType=N'GoodsReceiptCostDocument'
                  AND EXISTS
                  (
                    SELECT 1 FROM purchasing.GoodsReceiptCostDocuments cost
                    INNER JOIN dbo.GoodsReceipts receipt
                      ON receipt.GoodsReceiptId=cost.GoodsReceiptId
                     AND receipt.BusinessId=@BusinessId
                    WHERE ((@DocumentType=N'GoodsReceipt' AND cost.GoodsReceiptId=@DocumentId)
                      OR (@DocumentType=N'GoodsReceiptCostRevision' AND cost.CostRevisionId=@DocumentId))
                      AND cost.SourceEntryId IS NULL
                      AND cost.CostDocumentId=job.SourceDocumentId
                  )
                )
            """;
        const string snapshot = "SET TRANSACTION ISOLATION LEVEL SNAPSHOT;";
        await using var command = new SqlCommand($"""
            {(includeDependencies ? string.Empty : snapshot)}
            SELECT job.SourceDocumentId,job.SourceDocumentType,job.AttemptCount
            FROM dbo.AccountingPostingJobs job
            WHERE job.BusinessId=@BusinessId
              AND job.Status NOT IN(N'Posted',N'CommercialEffectsApplied')
              AND (job.SourceDocumentType<>N'Expense' OR NOT EXISTS(
                SELECT 1 FROM dispatch.UnreleasedExpenses held
                WHERE held.BusinessId=job.BusinessId AND held.ExpenseId=job.SourceDocumentId))
              AND
              (
                (job.SourceDocumentId=@DocumentId AND job.SourceDocumentType=@DocumentType)
                {(includeDependencies ? dependencies : string.Empty)}
              )
            ORDER BY CASE WHEN @DocumentType=N'DispatchCashDifference' AND job.SourceDocumentId=@DocumentId THEN 2
                          WHEN job.SourceDocumentId=@DocumentId THEN 0 ELSE 1 END,
                     job.SourceDocumentId;
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@DocumentType", documentType);
        var result = new List<AccountingPendingWork>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new AccountingPendingWork(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
        return result;
    }
}
