CREATE FUNCTION accounting.SaleRefundAvailability(@TenantId uniqueidentifier,@BusinessId uniqueidentifier,@DocumentId uniqueidentifier)
RETURNS TABLE
AS RETURN
(
    SELECT CONVERT(decimal(19,4),CASE WHEN collected.Amount>COALESCE(refunded.Amount,0)
      THEN collected.Amount-COALESCE(refunded.Amount,0) ELSE 0 END) AvailableAmount
    FROM dbo.SalesDocuments sale
    JOIN dbo.Businesses business ON business.BusinessId=sale.BusinessId AND business.TenantId=@TenantId
    OUTER APPLY (
      SELECT SUM(tender.EffectiveAmount) Amount
      FROM accounting.SalePaymentPostingFacts(@TenantId,@BusinessId,@DocumentId) tender
      WHERE tender.CollectedOutsideDispatch=1 AND tender.EffectivePaymentReady=1
        AND tender.EffectiveMethodCode IN(N'Cash',N'DebitCard',N'CreditCard',N'Transfer',N'Deposit')
    ) direct
    OUTER APPLY (
      SELECT SUM(collection.Amount) Amount
      FROM accounting.SaleCreditCollectionFacts(@TenantId,@BusinessId,
        CONCAT(N'[{"DocumentId":"',CONVERT(nvarchar(36),@DocumentId),N'"}]')) collection
      -- Dispatch credit advances are native receivable payments, counted below.
      WHERE sale.CollectionMode=N'Session'
        AND collection.MethodCode IN(N'Cash',N'DebitCard',N'CreditCard',N'Transfer',N'Deposit')
    ) creditCorrections
    OUTER APPLY (
      SELECT SUM(payment.Amount) Amount
      FROM dbo.DispatchSourceDocuments source
      JOIN dbo.WorkSessions session ON session.DispatchId=source.DispatchId AND session.Kind=N'Dispatch'
        AND session.BusinessId=@BusinessId AND session.TenantId=@TenantId
      JOIN dbo.WorkSessionClosures closure ON closure.WorkSessionId=session.WorkSessionId
      JOIN dbo.AccountingPostingJobs posted ON posted.SourceDocumentId=closure.WorkSessionClosureId
        AND posted.SourceDocumentType=N'DispatchCashDifference' AND posted.BusinessId=@BusinessId AND posted.TenantId=@TenantId
        AND posted.Status IN(N'Posted',N'CommercialEffectsApplied')
      CROSS APPLY dispatch.EffectivePayments(source.DispatchId) payment
      WHERE source.SourceDocumentId=@DocumentId AND sale.CollectionMode=N'Dispatch'
        AND payment.DispatchSourceDocumentId=source.DispatchSourceDocumentId AND payment.ApplicationType=N'InvoicePayment'
        AND payment.MethodCode IN(N'Cash',N'DebitCard',N'CreditCard',N'Transfer',N'Deposit')
    ) dispatchPayments
    OUTER APPLY (
      -- When one voucher mixes treasury and non-cash lines without assigning
      -- those lines to specific documents, only the provable minimum is refundable.
      SELECT SUM(CASE WHEN applied.Amount>unfunded.Amount THEN applied.Amount-unfunded.Amount ELSE 0 END) Amount
      FROM (
        SELECT facts.PaymentId,CONVERT(decimal(19,4),SUM(facts.Amount)) Amount
        FROM dbo.Receivables position
        JOIN accounting.PortfolioAppliedAmounts(@BusinessId,N'Receivable') facts ON facts.PositionId=position.ReceivableId
        WHERE position.BusinessId=@BusinessId AND position.SourceDocumentId=@DocumentId
          AND position.SourceDocumentType=sale.DocumentType
        GROUP BY facts.PaymentId
      ) applied
      JOIN dbo.CustomerPayments payment ON payment.PaymentId=applied.PaymentId
        AND payment.BusinessId=@BusinessId AND payment.Status=N'Processed'
      CROSS APPLY (
        SELECT CONVERT(decimal(19,4),SUM(tender.Amount)) Amount
        FROM dbo.CustomerPaymentTenders tender
        WHERE tender.PaymentId=payment.PaymentId
          AND tender.MethodCode IN(N'Cash',N'DebitCard',N'CreditCard',N'Transfer',N'Deposit')
      ) treasury
      CROSS APPLY (SELECT CASE WHEN payment.TotalAmount>COALESCE(treasury.Amount,0)
        THEN payment.TotalAmount-COALESCE(treasury.Amount,0) ELSE 0 END Amount) unfunded
    ) collections
    CROSS APPLY (SELECT COALESCE(CONVERT(decimal(19,4),direct.Amount),0)
      +COALESCE(CONVERT(decimal(19,4),creditCorrections.Amount),0)
      +COALESCE(CONVERT(decimal(19,4),dispatchPayments.Amount),0)
      +COALESCE(CONVERT(decimal(19,4),collections.Amount),0) Amount) collected
    OUTER APPLY (
      SELECT CONVERT(decimal(19,4),SUM(COALESCE(tax.NetAmount,returned.TotalAmount)-COALESCE(returned.ReceivableReversalAmount,0))) Amount
      FROM dbo.SalesReturns returned
      LEFT JOIN dbo.DocumentWithholdingSnapshots tax ON tax.DocumentId=returned.ReturnId
        AND tax.BusinessId=returned.BusinessId AND tax.DocumentType=N'SalesReturn'
      WHERE returned.OriginalDocumentId=@DocumentId AND returned.BusinessId=@BusinessId AND returned.EconomicResolution=N'Refund'
    ) refunded
    WHERE sale.DocumentId=@DocumentId AND sale.BusinessId=@BusinessId
);
GO
