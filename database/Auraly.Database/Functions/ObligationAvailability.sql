CREATE FUNCTION accounting.ObligationAvailability
(
    @BusinessId uniqueidentifier,
    @SubledgerKind nvarchar(16),
    @SubledgerId uniqueidentifier,
    @OutstandingAmount decimal(19,4),
    @ExcludedAdjustmentId uniqueidentifier
)
RETURNS TABLE
AS RETURN
(
    SELECT reserved.PendingPaymentAmount,
        adjustments.PendingAdjustmentAmount+applications.PendingIndexedAdjustmentAmount PendingAdjustmentAmount,
        @OutstandingAmount-reserved.PendingPaymentAmount-adjustments.PendingAdjustmentAmount-applications.PendingApplicationAmount AvailableAmount,
        adjustments.PendingAdjustmentCount+applications.PendingIndexedAdjustmentCount PendingAdjustmentCount,
        applications.PendingApplicationAmount-applications.PendingIndexedAdjustmentAmount PendingApplicationAmount,applications.PendingCancellationCount,
        applications.SourceCancelled
    FROM (SELECT
        COALESCE((SELECT SUM(payment.Amount) FROM
        (
            SELECT a.Amount+COALESCE(a.FinancialDiscountAdjustment,0) Amount
            FROM dbo.SupplierPaymentApplications a
            JOIN dbo.SupplierPayments p ON p.PaymentId=a.PaymentId
            WHERE @SubledgerKind=N'Payable' AND a.PayableId=@SubledgerId
                AND p.BusinessId=@BusinessId AND a.AppliedAt IS NULL AND p.Status=N'Accepted'
            UNION ALL
            SELECT a.Amount
            FROM dbo.CustomerPaymentApplications a
            JOIN dbo.CustomerPayments p ON p.PaymentId=a.PaymentId
            WHERE @SubledgerKind=N'Receivable' AND a.ReceivableId=@SubledgerId
                AND p.BusinessId=@BusinessId AND a.AppliedAt IS NULL AND p.Status=N'Accepted'
        ) payment),CONVERT(decimal(19,4),0)) PendingPaymentAmount) reserved
    CROSS APPLY (SELECT
        COALESCE(SUM(CASE WHEN JSON_VALUE(s.PayloadJson,'$.Direction')=N'Decrease'
            THEN CONVERT(decimal(19,4),JSON_VALUE(s.PayloadJson,'$.Amount')) ELSE 0 END),
            CONVERT(decimal(19,4),0)) PendingAdjustmentAmount,
        COUNT_BIG(*) PendingAdjustmentCount
            FROM dbo.AccountingSourceDocuments s
              WITH(FORCESEEK(IX_AccountingSourceDocuments_AdjustmentObligation(BusinessId,AdjustmentObligationId)))
            WHERE s.BusinessId=@BusinessId AND s.SourceDocumentType=N'AccountAdjustment'
                AND s.AdjustmentObligationId=@SubledgerId
                AND (@ExcludedAdjustmentId IS NULL OR s.SourceDocumentId<>@ExcludedAdjustmentId)
                AND JSON_VALUE(s.PayloadJson,'$.SubledgerKind')=@SubledgerKind
                AND NOT EXISTS(SELECT 1 FROM dbo.PayableTransactions t
                    WHERE @SubledgerKind=N'Payable' AND t.PayableId=@SubledgerId
                        AND t.TransactionType=N'Adjustment' AND t.SourceDocumentId=s.SourceDocumentId)
                AND NOT EXISTS(SELECT 1 FROM dbo.ReceivableTransactions t
                    WHERE @SubledgerKind=N'Receivable' AND t.ReceivableId=@SubledgerId
                        AND t.TransactionType=N'Adjustment' AND t.SourceDocumentId=s.SourceDocumentId)
    ) manualAdjustments
    CROSS APPLY (SELECT COALESCE(SUM(revision.PendingPayableDecrease),CONVERT(decimal(19,4),0)) PendingAdjustmentAmount,
        COUNT_BIG(*) PendingAdjustmentCount
      FROM dbo.Payables payable
      JOIN purchasing.GoodsReceiptCostRevisions revision
        ON revision.GoodsReceiptId=payable.SourceDocumentId
        AND revision.BusinessId=payable.BusinessId
        AND revision.PendingPayableDecrease>0
      WHERE @SubledgerKind=N'Payable' AND payable.PayableId=@SubledgerId
        AND payable.BusinessId=@BusinessId AND payable.SourceDocumentType=N'GoodsReceipt'
        AND NOT EXISTS(SELECT 1 FROM dbo.PayableTransactions effect
          WHERE effect.PayableId=payable.PayableId AND effect.SourceDocumentId=revision.RevisionId
            AND effect.TransactionType=N'Adjustment')
    ) costAdjustments
    CROSS APPLY (SELECT manualAdjustments.PendingAdjustmentAmount+
        costAdjustments.PendingAdjustmentAmount PendingAdjustmentAmount,
        manualAdjustments.PendingAdjustmentCount+
        costAdjustments.PendingAdjustmentCount PendingAdjustmentCount) adjustments
    CROSS APPLY(SELECT COALESCE(SUM(target.Amount),CONVERT(decimal(19,4),0)) PendingApplicationAmount,
        COALESCE(SUM(CASE WHEN target.EffectKind=N'Adjustment' THEN target.Amount ELSE 0 END),CONVERT(decimal(19,4),0)) PendingIndexedAdjustmentAmount,
        COUNT_BIG(CASE WHEN target.EffectKind=N'Adjustment' THEN 1 END) PendingIndexedAdjustmentCount,
        COALESCE(MAX(CASE WHEN target.EffectKind=N'Cancellation' THEN 1 ELSE 0 END),0) PendingCancellationCount,
        CONVERT(bit,COALESCE(MAX(CASE WHEN target.EffectKind=N'Cancelled' THEN 1 ELSE 0 END),0)) SourceCancelled
      FROM (
      SELECT target.Amount,target.EffectKind FROM accounting.SourcePositionIndex target
      WHERE target.BusinessId=@BusinessId AND target.SubledgerKind=@SubledgerKind AND target.SubledgerId=@SubledgerId
        AND target.EffectKind IN(N'CreditApplication',N'Cancellation',N'Adjustment',N'Reapplication')
        -- EffectId is the immutable transaction PK. A cached plan optimized
        -- for one adjustment otherwise seeks only by obligation and repeatedly
        -- reads its entire history for each indexed effect (quadratic growth).
        -- Retain all source/position checks after the single-key lookup.
        AND NOT EXISTS(SELECT 1 FROM dbo.PayableTransactions applied
          WITH(FORCESEEK(PK_PayableTransactions(PayableTransactionId))) WHERE @SubledgerKind=N'Payable'
          AND applied.PayableTransactionId=target.EffectId AND applied.PayableId=@SubledgerId
          AND applied.SourceDocumentId=target.SourceDocumentId AND applied.SourceDocumentType=target.SourceDocumentType
          AND applied.TransactionType=CASE target.EffectKind WHEN N'Cancellation' THEN N'Credit' WHEN N'Adjustment' THEN N'Adjustment' ELSE N'CreditApplication' END)
        AND NOT EXISTS(SELECT 1 FROM dbo.ReceivableTransactions applied
          WITH(FORCESEEK(PK_ReceivableTransactions(ReceivableTransactionId))) WHERE @SubledgerKind=N'Receivable'
          AND applied.ReceivableTransactionId=target.EffectId AND applied.ReceivableId=@SubledgerId
          AND applied.SourceDocumentId=target.SourceDocumentId AND applied.SourceDocumentType=target.SourceDocumentType
          AND applied.TransactionType=CASE target.EffectKind WHEN N'Cancellation' THEN N'Reversal' WHEN N'Adjustment' THEN N'Adjustment'
            WHEN N'Reapplication' THEN N'Payment' ELSE N'CreditApplication' END)
        AND NOT EXISTS(SELECT 1 FROM dbo.SupplierCreditTransactions applied WHERE @SubledgerKind=N'SupplierCredit'
          AND applied.SupplierCreditTransactionId=target.EffectId AND applied.SupplierCreditId=@SubledgerId
          AND applied.SourceDocumentId=target.SourceDocumentId AND applied.SourceDocumentType=target.SourceDocumentType
          AND applied.TransactionType=N'Application')
        AND NOT EXISTS(SELECT 1 FROM dbo.CustomerCreditTransactions applied WHERE @SubledgerKind=N'CustomerCredit'
          AND applied.CustomerCreditTransactionId=target.EffectId AND applied.CustomerCreditId=@SubledgerId
          AND applied.SourceDocumentId=target.SourceDocumentId AND applied.SourceDocumentType=target.SourceDocumentType
          AND applied.TransactionType=N'Application')
      UNION ALL
      -- Native returns reserve their accepted credit application before the
      -- document worker reaches financial posting. They already own this state;
      -- no second position index or balance is introduced for them.
      SELECT CASE WHEN returned.EconomicResolution=N'CustomerCredit' THEN COALESCE(tax.NetAmount,returned.TotalAmount)
          ELSE returned.ReceivableReversalAmount END,N'CreditApplication'
      FROM dbo.Receivables receivable
      JOIN dbo.SalesDocuments original ON original.DocumentId=receivable.SourceDocumentId
        AND original.DocumentType=receivable.SourceDocumentType AND original.BusinessId=receivable.BusinessId
      JOIN dbo.SalesReturns returned ON returned.OriginalDocumentId=original.DocumentId
        AND returned.BusinessId=receivable.BusinessId
      LEFT JOIN dbo.DocumentWithholdingSnapshots tax ON tax.DocumentId=returned.ReturnId
        AND tax.DocumentType=N'SalesReturn' AND tax.BusinessId=returned.BusinessId
      WHERE @SubledgerKind=N'Receivable' AND receivable.ReceivableId=@SubledgerId AND receivable.BusinessId=@BusinessId
        AND returned.EconomicResolution IN(N'CustomerCredit',N'ReverseUncollected',N'Refund')
        AND (returned.EconomicResolution=N'CustomerCredit' OR returned.ReceivableReversalAmount>0)
        AND (@ExcludedAdjustmentId IS NULL OR returned.ReturnId<>@ExcludedAdjustmentId)
        AND NOT EXISTS(SELECT 1 FROM dbo.AccountingPostingJobs posting WHERE posting.SourceDocumentId=returned.ReturnId
          AND posting.SourceDocumentType=N'SalesReturn' AND posting.BusinessId=@BusinessId
          AND posting.Status IN(N'Posted',N'CommercialEffectsApplied'))
        AND NOT EXISTS(SELECT 1 FROM dbo.SalesReturnReceivableApplications applied
          WHERE applied.ReturnId=returned.ReturnId AND applied.ReceivableId=receivable.ReceivableId)
      UNION ALL
      -- A replacement owns the old credit until the posting processor cancels it.
      SELECT CASE WHEN credit.Status=N'Cancelled' THEN 0 ELSE @OutstandingAmount END,
        CASE WHEN credit.Status=N'Cancelled' THEN N'Cancelled' ELSE N'Cancellation' END
      FROM dbo.SupplierCredits credit
      JOIN dbo.PurchaseReturns replacement ON replacement.ReplacesReturnId=credit.SourcePurchaseReturnId
        AND replacement.BusinessId=credit.BusinessId
      WHERE @SubledgerKind=N'SupplierCredit' AND credit.SupplierCreditId=@SubledgerId
        AND credit.BusinessId=@BusinessId
        AND (@ExcludedAdjustmentId IS NULL OR replacement.PurchaseReturnId<>@ExcludedAdjustmentId)
      UNION ALL
      -- Native expense cancellation already owns its durable state. Reserve
      -- its entire outstanding obligation here, alongside manual cancellation,
      -- until the same accounting processor applies it. No second balance/index.
      SELECT CASE WHEN expense.Status=N'CancellationPending' THEN @OutstandingAmount ELSE 0 END,
        CASE WHEN expense.Status=N'CancellationPending' THEN N'Cancellation' ELSE N'Cancelled' END
      FROM dbo.Payables payable
      JOIN dbo.Expenses expense ON expense.ExpenseId=payable.SourceDocumentId
        AND expense.BusinessId=payable.BusinessId AND expense.Status IN(N'CancellationPending',N'Cancelled')
      WHERE @SubledgerKind=N'Payable' AND payable.PayableId=@SubledgerId
        AND payable.BusinessId=@BusinessId AND payable.SourceDocumentType=N'Expense'
      ) target
    ) applications
);
GO
