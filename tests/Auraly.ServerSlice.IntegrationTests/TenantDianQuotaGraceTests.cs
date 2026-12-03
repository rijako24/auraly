using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class TenantDianQuotaGraceTests(ServerSliceFixture fixture)
{
    [Theory]
    [InlineData("Monthly", 1)]
    [InlineData("Annual", 12)]
    public async Task Paid_term_opens_capacity_and_debt_never_blocks_operations(
        string billingPeriod, int months)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var now = DateTimeOffset.UtcNow;
        var end = now.AddDays(10);
        try
        {
            await using (var arrange = new SqlCommand("""
                UPDATE billing.TenantSubscriptions
                SET BillingPeriod=@BillingPeriod,Status=N'PastDue',
                    CurrentPeriodStart=DATEADD(month,-@Months,@End),CurrentPeriodEnd=@End,
                    DianDocumentMonthlyLimit=1,BillingAnchorDay=DAY(@End)
                WHERE TenantId=@TenantId;
                UPDATE billing.TenantSubscriptionUsagePeriods
                SET PeriodStart=DATEADD(month,-@Months-1,@End),PeriodEnd=DATEADD(month,-@Months,@End),
                    DianDocumentsUsed=0
                WHERE TenantSubscriptionId=(SELECT TenantSubscriptionId
                    FROM billing.TenantSubscriptions WHERE TenantId=@TenantId);
                """, connection, transaction))
            {
                arrange.Parameters.AddWithValue("@TenantId", fixture.TenantId);
                arrange.Parameters.AddWithValue("@End", end);
                arrange.Parameters.AddWithValue("@BillingPeriod", billingPeriod);
                arrange.Parameters.AddWithValue("@Months", months);
                await arrange.ExecuteNonQueryAsync();
            }

            Assert.True(await HasQuotaAsync());
            var firstDocumentId = Guid.NewGuid();
            var first = await ReserveAsync(firstDocumentId, now);
            Assert.True(first.Reserved);
            Assert.Null(first.Reason);
            Assert.True((await ReserveAsync(firstDocumentId, now)).Reserved);
            var second = await ReserveAsync(Guid.NewGuid(), now);
            Assert.False(second.Reserved);
            Assert.Equal("QuotaExhausted", second.Reason);
            Assert.False(await HasQuotaAsync());

            await using (var verify = new SqlCommand("""
                SELECT DianDocumentsUsed FROM billing.TenantSubscriptionUsagePeriods
                WHERE TenantSubscriptionId=(SELECT TenantSubscriptionId
                    FROM billing.TenantSubscriptions WHERE TenantId=@TenantId)
                  AND PeriodStart<=@Now AND PeriodEnd>@Now;
                """, connection, transaction))
            {
                verify.Parameters.AddWithValue("@TenantId", fixture.TenantId);
                verify.Parameters.AddWithValue("@Now", now);
                Assert.Equal(1, Convert.ToInt32(await verify.ExecuteScalarAsync()));
            }

            Assert.False(await IsBlockedAsync());
            await using (var expire = new SqlCommand("""
                UPDATE billing.TenantSubscriptions
                SET CurrentPeriodEnd=DATEADD(day,-11,@Now)
                WHERE TenantId=@TenantId;
                """, connection, transaction))
            {
                expire.Parameters.AddWithValue("@TenantId", fixture.TenantId);
                expire.Parameters.AddWithValue("@Now", now);
                await expire.ExecuteNonQueryAsync();
            }
            Assert.False(await IsBlockedAsync());
            var inactive = await ReserveAsync(Guid.NewGuid(), now);
            Assert.False(inactive.Reserved);
            Assert.Equal("QuotaExhausted", inactive.Reason);

            await using (var deactivate = new SqlCommand(
                "UPDATE dbo.Tenants SET IsActive=0 WHERE TenantId=@TenantId;", connection, transaction))
            {
                deactivate.Parameters.AddWithValue("@TenantId", fixture.TenantId);
                await deactivate.ExecuteNonQueryAsync();
            }
            Assert.True(await IsBlockedAsync());
            Assert.Equal("TenantInactive", (await ReserveAsync(Guid.NewGuid(), now)).Reason);
        }
        finally
        {
            await transaction.RollbackAsync();
        }

        async Task<(bool Reserved, string? Reason)> ReserveAsync(Guid documentId, DateTimeOffset at)
        {
            await using var reserve = new SqlCommand(
                "dbo.TenantDianDocumentQuotaReserve", connection, transaction)
            { CommandType = System.Data.CommandType.StoredProcedure };
            reserve.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            reserve.Parameters.AddWithValue("@DocumentId", documentId);
            reserve.Parameters.AddWithValue("@DocumentKind", "Invoice");
            reserve.Parameters.AddWithValue("@Now", at);
            var reserved = reserve.Parameters.Add("@Reserved", System.Data.SqlDbType.Bit);
            reserved.Direction = System.Data.ParameterDirection.Output;
            var reason = reserve.Parameters.Add("@FailureReason", System.Data.SqlDbType.NVarChar, 32);
            reason.Direction = System.Data.ParameterDirection.Output;
            await reserve.ExecuteNonQueryAsync();
            return (reserved.Value is true, reason.Value as string);
        }

        async Task<bool> HasQuotaAsync()
        {
            await using var check = new SqlCommand(
                "SELECT HasQuota FROM billing.TenantDianQuotaSnapshot(@TenantId,@Now);", connection, transaction);
            check.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            check.Parameters.AddWithValue("@Now", now);
            return Convert.ToBoolean(await check.ExecuteScalarAsync());
        }

        async Task<bool> IsBlockedAsync()
        {
            await using var check = new SqlCommand(
                "dbo.TenantSubscriptionSuspensionGet", connection, transaction)
            { CommandType = System.Data.CommandType.StoredProcedure };
            check.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            return Convert.ToBoolean(await check.ExecuteScalarAsync());
        }
    }

    [Theory]
    [InlineData("Invoice")]
    [InlineData("SupportDocument")]
    [InlineData("ElectronicPayroll")]
    public async Task Monthly_capacity_and_manual_tenant_activation_are_independent_of_unpaid_renewal(string kind)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.FromHours(-5));
        try
        {
            await using var arrange = new SqlCommand("""
                UPDATE billing.TenantSubscriptions SET Status=N'Suspended',
                  CurrentPeriodStart=DATEADD(month,-3,@Now),CurrentPeriodEnd=DATEADD(month,-2,@Now),
                  DianDocumentMonthlyLimit=1,CreatedAt=DATEADD(month,-3,@Now),BillingAnchorDay=DAY(@Now)
                WHERE TenantId=@TenantId;
                UPDATE periodValue SET PeriodStart=DATEADD(month,-3,@Now),PeriodEnd=DATEADD(month,-2,@Now)
                FROM billing.TenantSubscriptionUsagePeriods periodValue
                JOIN billing.TenantSubscriptions subscription ON subscription.TenantSubscriptionId=periodValue.TenantSubscriptionId
                WHERE subscription.TenantId=@TenantId;
                """, connection, transaction);
            arrange.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            arrange.Parameters.AddWithValue("@Now", now);
            await arrange.ExecuteNonQueryAsync();

            var original = Guid.NewGuid();
            Assert.Equal((true, (string?)null), await ReserveAsync(original, now));
            Assert.Equal((true, (string?)null), await ReserveAsync(original, now));
            Assert.Equal((false, "QuotaExhausted"), await ReserveAsync(Guid.NewGuid(), now));
            var next = now.AddMonths(1);
            Assert.Equal((true, (string?)null), await ReserveAsync(Guid.NewGuid(), next));
            Assert.Equal((false, "QuotaExhausted"), await ReserveAsync(Guid.NewGuid(), next));
            using var check = new SqlCommand("dbo.TenantSubscriptionSuspensionGet", connection, transaction)
            { CommandType = System.Data.CommandType.StoredProcedure };
            check.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            Assert.False(Convert.ToBoolean(await check.ExecuteScalarAsync()));

            await using var setActive = new SqlCommand("UPDATE dbo.Tenants SET IsActive=@IsActive WHERE TenantId=@TenantId;", connection, transaction);
            setActive.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            var isActive = setActive.Parameters.Add("@IsActive", System.Data.SqlDbType.Bit);
            isActive.Value = false;
            await setActive.ExecuteNonQueryAsync();
            Assert.Equal((false, "TenantInactive"), await ReserveAsync(Guid.NewGuid(), next.AddMonths(1)));
            isActive.Value = true;
            await setActive.ExecuteNonQueryAsync();
            Assert.Equal((true, (string?)null), await ReserveAsync(Guid.NewGuid(), next.AddMonths(1)));
        }
        finally { await transaction.RollbackAsync(); }

        async Task<(bool, string?)> ReserveAsync(Guid documentId, DateTimeOffset at)
        {
            await using var reserve = new SqlCommand("dbo.TenantDianDocumentQuotaReserve", connection, transaction)
            { CommandType = System.Data.CommandType.StoredProcedure };
            reserve.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            reserve.Parameters.AddWithValue("@DocumentId", documentId);
            reserve.Parameters.AddWithValue("@DocumentKind", kind);
            reserve.Parameters.AddWithValue("@Now", at);
            var reserved = reserve.Parameters.Add("@Reserved", System.Data.SqlDbType.Bit);
            reserved.Direction = System.Data.ParameterDirection.Output;
            var reason = reserve.Parameters.Add("@FailureReason", System.Data.SqlDbType.NVarChar, 32);
            reason.Direction = System.Data.ParameterDirection.Output;
            await reserve.ExecuteNonQueryAsync();
            return (reserved.Value is true, reason.Value as string);
        }
    }
}
