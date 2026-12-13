CREATE FUNCTION accounting.PaymentMethodAccountReadiness(
    @TenantId uniqueidentifier,@MethodCode nvarchar(32),@AccountId uniqueidentifier)
RETURNS TABLE
AS RETURN
(
    SELECT SourceType,AccountId FROM accounting.PaymentMethodCandidateReadiness(@TenantId,@MethodCode,@AccountId,NULL)
);
GO
