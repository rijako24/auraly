CREATE FUNCTION billing.TenantDianQuotaSnapshot
(
    @TenantId UNIQUEIDENTIFIER,
    @Now DATETIMEOFFSET(7)
)
RETURNS TABLE
AS RETURN
(
    SELECT subscription.TenantSubscriptionId,
           periodValue.TenantSubscriptionUsagePeriodId,
           cycle.PeriodStart AS QuotaPeriodStart,
           cycle.PeriodEnd AS QuotaPeriodEnd,
           COALESCE(subscription.DianDocumentMonthlyLimit,0) AS DocumentLimit,
           COALESCE(periodValue.DianDocumentsUsed,0) AS DocumentsUsed,
           CONVERT(bit,CASE WHEN tenant.IsActive=1 AND
             (subscription.TenantSubscriptionId IS NULL OR
              COALESCE(periodValue.DianDocumentsUsed,0)<subscription.DianDocumentMonthlyLimit)
             THEN 1 ELSE 0 END) AS HasQuota
    FROM dbo.Tenants tenant
    LEFT JOIN billing.TenantSubscriptions subscription ON subscription.TenantId=tenant.TenantId
    CROSS APPLY(VALUES(DATEDIFF(month,CONVERT(datetime2,subscription.CreatedAt),
        CONVERT(datetime2,SWITCHOFFSET(@Now,DATEPART(tzoffset,subscription.CreatedAt)))))) months(OffsetValue)
    CROSS APPLY(VALUES(CASE WHEN billing.TenantSubscriptionPeriodBoundary(
        subscription.CreatedAt,months.OffsetValue,subscription.BillingAnchorDay)>@Now
        THEN months.OffsetValue-1 ELSE months.OffsetValue END)) anchor(OffsetValue)
    CROSS APPLY(VALUES(
        billing.TenantSubscriptionPeriodBoundary(subscription.CreatedAt,anchor.OffsetValue,subscription.BillingAnchorDay),
        billing.TenantSubscriptionPeriodBoundary(subscription.CreatedAt,anchor.OffsetValue+1,subscription.BillingAnchorDay)
    )) cycle(PeriodStart,PeriodEnd)
    OUTER APPLY(
        SELECT TOP(1) usageValue.TenantSubscriptionUsagePeriodId,
               SUM(usageValue.DianDocumentsUsed) OVER () AS DianDocumentsUsed
        FROM billing.TenantSubscriptionUsagePeriods usageValue
        WHERE usageValue.TenantSubscriptionId=subscription.TenantSubscriptionId
          AND usageValue.PeriodStart>=cycle.PeriodStart AND usageValue.PeriodStart<cycle.PeriodEnd
          AND usageValue.PeriodStart<=@Now
        ORDER BY usageValue.PeriodStart
    ) periodValue
    WHERE tenant.TenantId=@TenantId
);
GO
