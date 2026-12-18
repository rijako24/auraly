-- The receipt capture remains immutable. The history shows the posted destination
-- and keeps using the original capture while a correction is pending or failed.
CREATE FUNCTION accounting.ReceiptHistoryApplications(
  @TenantId uniqueidentifier,@BusinessId uniqueidentifier,@PaymentId uniqueidentifier)
RETURNS TABLE
AS RETURN
(
  SELECT application.PaymentId,application.ReceivableId,application.Amount,application.LineNumber
  FROM dbo.CustomerPaymentApplications application
  WHERE application.PaymentId=@PaymentId AND NOT EXISTS(
    SELECT 1 FROM accounting.ReceiptReappliedAmounts moved
    WHERE moved.TenantId=@TenantId AND moved.BusinessId=@BusinessId AND moved.PaymentId=@PaymentId)
  UNION ALL
  SELECT moved.PaymentId,moved.ReceivableId,moved.Amount,0
  FROM accounting.ReceiptReappliedAmounts moved
  WHERE moved.TenantId=@TenantId AND moved.BusinessId=@BusinessId AND moved.PaymentId=@PaymentId
);
GO
