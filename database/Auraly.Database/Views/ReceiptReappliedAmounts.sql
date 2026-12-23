CREATE VIEW accounting.ReceiptReappliedAmounts
AS
SELECT source.TenantId,source.BusinessId,COALESCE(source.VoucherRevisionRootId,source.ReversesDocumentId) PaymentId,
  source.SourceDocumentId CorrectionDocumentId,applied.ReceivableId,applied.Amount,
  applied.OccurredAt,applied.CreatedAt,applied.ReceivableTransactionId TransactionId
FROM accounting.SourcePositionIndex target WITH(INDEX(IX_SourcePositionIndex_ReceiptReapplication))
JOIN dbo.AccountingSourceDocuments source ON source.SourceDocumentId=target.SourceDocumentId
  AND source.SourceDocumentType=target.SourceDocumentType AND source.TenantId=target.TenantId AND source.BusinessId=target.BusinessId
JOIN dbo.ReceivableTransactions applied ON applied.ReceivableTransactionId=target.EffectId
  AND applied.ReceivableId=target.SubledgerId AND applied.SourceDocumentId=target.SourceDocumentId
  AND applied.SourceDocumentType=target.SourceDocumentType AND applied.TransactionType=N'Payment'
WHERE target.SubledgerKind=N'Receivable' AND target.EffectKind=N'Reapplication';
GO
