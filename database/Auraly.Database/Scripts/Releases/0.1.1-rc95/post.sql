-- Verify the DACPAC installed the closure rule before clients can record
-- a credit delivery without an evidence attachment.
DECLARE @PaymentTotalsDefinition nvarchar(max) =
    OBJECT_DEFINITION(OBJECT_ID(N'dispatch.PaymentTotals', N'IF'));

IF @PaymentTotalsDefinition IS NULL
    OR @PaymentTotalsDefinition NOT LIKE N'%IsDeliveredCredit%'
    OR CHARINDEX(N'''CreditDocument''', @PaymentTotalsDefinition) > 0
    THROW 51000, N'El cálculo de cierre debe reconocer el crédito por la factura entregada.', 1;
GO
