CREATE FUNCTION accounting.DisbursementCorrectionReopenedAmounts(@Payload nvarchar(max))
RETURNS TABLE
AS RETURN
(
    SELECT restored.SubledgerKind,restored.PositionId,SUM(restored.Amount) Amount
    FROM
    (
      SELECT application.SubledgerKind,application.PositionId,application.Amount
      FROM OPENJSON(@Payload,'$.FinancialEffects.Unapplications')
        WITH(SubledgerKind nvarchar(16),PositionId uniqueidentifier,Amount decimal(19,4),ReversedTransactionType nvarchar(24)) application
      WHERE application.ReversedTransactionType IN(N'DisbursementCorrection',N'ReceiptCorrection')
      UNION ALL
      SELECT adjustment.SubledgerKind,adjustment.PositionId,adjustment.Amount
      FROM OPENJSON(@Payload,'$.DisbursementReversal.Adjustments')
        WITH(SubledgerKind nvarchar(16),PositionId uniqueidentifier,Amount decimal(19,4)) adjustment
    ) restored
    WHERE JSON_VALUE(@Payload,'$.VoucherTypeCode') IN(N'Disbursement',N'CashReceipt')
      AND TRY_CONVERT(uniqueidentifier,JSON_VALUE(@Payload,'$.ReversesDocumentId')) IS NOT NULL
      AND JSON_QUERY(@Payload,'$.DisbursementReversal') IS NOT NULL
    GROUP BY restored.SubledgerKind,restored.PositionId
);
GO
