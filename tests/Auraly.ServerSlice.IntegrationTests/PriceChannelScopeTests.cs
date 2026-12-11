using Auraly.Domain.Pricing;
using Auraly.Platform.Application.Common.Exceptions;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Application.Identity.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PriceChannelScopeTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Changing_a_site_policy_confirms_its_impact_and_protects_the_last_shared_site()
    {
        var tenant = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var channel = Guid.NewGuid();
        await using var db = new SqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        await using var setup = new SqlCommand("""
            INSERT dbo.Tenants(TenantId,Name,Email) VALUES(@tenant,'Dos sedes','policy@test.local');
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,SharesProductPrices)
            VALUES(@first,@tenant,'Compartida','','','','','',1),(@second,@tenant,'Propia','','','','','',0);
            INSERT dbo.PriceChannels(PriceChannelId,TenantId,Code,Name,ScopeKind,IsActive,CreatedAt)
            VALUES(@channel,@tenant,'MAY','Mayorista','Shared',1,SYSDATETIMEOFFSET());
            """, db);
        setup.Parameters.AddWithValue("@tenant", tenant);
        setup.Parameters.AddWithValue("@first", first);
        setup.Parameters.AddWithValue("@second", second);
        setup.Parameters.AddWithValue("@channel", channel);
        await setup.ExecuteNonQueryAsync();

        var join = new UpdateBusinessRequest(null,null,null,null,null,null,null,true);
        var leave = join with { SharesProductPrices = false };
        using var read = fixture.Services.CreateScope();
        var reader = read.ServiceProvider.GetRequiredService<IBusinessAdminService>();
        var last = await reader.GetPriceChannelImpactAsync(tenant, first, false, true, default);
        Assert.True(Assert.Single(last.Channels).LosesLastSite);
        await Assert.ThrowsAsync<ConflictException>(() => Update(first, leave with { PriceChannelConfirmation = last.Confirmation }));
        var gain = await reader.GetPriceChannelImpactAsync(tenant, second, true, true, default);
        Assert.True(Assert.Single(gain.Channels).AppliesAfter);
        await Assert.ThrowsAsync<ConflictException>(() => Update(second, join));
        await Update(second, join with { PriceChannelConfirmation = gain.Confirmation });
        var loss = await reader.GetPriceChannelImpactAsync(tenant, first, false, true, default);
        Assert.False(Assert.Single(loss.Channels).LosesLastSite);
        await Assert.ThrowsAsync<ConflictException>(() => Update(first, leave with { PriceChannelConfirmation = last.Confirmation }));
        await Update(first, leave with { PriceChannelConfirmation = loss.Confirmation });
        await using var result = new SqlCommand("SELECT BusinessId FROM dbo.EffectivePriceChannelBusinesses WHERE PriceChannelId=@id", db);
        result.Parameters.AddWithValue("@id", channel);
        await using var rows = await result.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal(second, rows.GetGuid(0));
        Assert.False(await rows.ReadAsync());

        async Task Update(Guid id, UpdateBusinessRequest request)
        {
            using var scope = fixture.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IBusinessAdminService>().UpdateAsync(tenant, false, id, request);
        }
    }

    [Fact]
    public async Task Four_sites_allow_exactly_one_price_group_for_each_quantity_channel()
    {
        var tenantId = Guid.NewGuid();
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var setup = new SqlCommand("""
            INSERT dbo.Tenants(TenantId,Name,Email) VALUES(@TenantId,'Scope test','scope@test.local');
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website)
            SELECT id,@TenantId,CONVERT(nvarchar(36),id),'','','','',''
            FROM OPENJSON(@Ids) WITH(id uniqueidentifier '$');
            """, connection, tx))
        {
            setup.Parameters.AddWithValue("@TenantId", tenantId);
            setup.Parameters.AddWithValue("@Ids", System.Text.Json.JsonSerializer.Serialize(ids));
            await setup.ExecuteNonQueryAsync();
        }
        for (var sharedMask = 0; sharedMask < 16; sharedMask++)
        {
            var sites = ids.Select((id, i) => new PriceChannelSite(id, (sharedMask & (1 << i)) != 0)).ToArray();
            var shared = sites.Where(site => site.SharesProductPrices).Select(site => site.Id).ToHashSet();
            var sharedIds = System.Text.Json.JsonSerializer.Serialize(shared);
            await using var configure = new SqlCommand("""
                UPDATE dbo.Businesses SET SharesProductPrices=CASE WHEN BusinessId IN (
                    SELECT id FROM OPENJSON(@SharedIds) WITH(id uniqueidentifier '$')) THEN 1 ELSE 0 END
                WHERE TenantId=@TenantId;
                """, connection, tx);
            configure.Parameters.AddWithValue("@TenantId", tenantId);
            configure.Parameters.AddWithValue("@SharedIds", sharedIds);
            await configure.ExecuteNonQueryAsync();
            for (var selectedMask = 1; selectedMask < 16; selectedMask++)
            {
                var selected = ids.Where((_, i) => (selectedMask & (1 << i)) != 0).ToArray();
                var valid = shared.SetEquals(selected) || selected.Length == 1 && !shared.Contains(selected[0]);
                var scope = PriceChannelScope.Resolve(true, ids[0], sites, selected);
                Assert.Equal(valid, scope is not null);
                if (scope is not null) await CheckCommercialScopeAsync(scope, "TieredProductPrice");
                var formula = PriceChannelScope.Resolve(false, ids[0], sites, selected);
                Assert.NotNull(formula);
                await CheckCommercialScopeAsync(formula, "SellAtAverageCost");
            }
            await CheckCommercialScopeAsync(PriceChannelScope.Resolve(false, ids[0], sites, null)!, "SellAtAverageCost");
        }

        async Task CheckCommercialScopeAsync(PriceChannelScope scope, string strategy)
        {
            var channelId = Guid.NewGuid();
            await using var cmd = new SqlCommand("""
                EXEC dbo.PriceSegmentCreate @Id=@Id,@BusinessId=@BusinessId,@Code=@Code,@Name='Test',
                    @Strategy=@Strategy,@ScopeKind=@Kind,@IndependentBusinessId=@Owner,@SelectedBusinessIds=@Ids;
                SELECT BusinessId FROM dbo.EffectivePriceChannelBusinesses WHERE PriceChannelId=@Id;
                """, connection, tx);
            cmd.Parameters.AddWithValue("@Id", channelId);
            cmd.Parameters.AddWithValue("@BusinessId", ids[0]);
            cmd.Parameters.AddWithValue("@Code", channelId.ToString("N"));
            cmd.Parameters.AddWithValue("@Strategy", strategy);
            cmd.Parameters.AddWithValue("@Kind", scope.Kind);
            cmd.Parameters.Add("@Owner", System.Data.SqlDbType.UniqueIdentifier).Value = (object?)scope.IndependentBusinessId ?? DBNull.Value;
            cmd.Parameters.AddWithValue("@Ids", System.Text.Json.JsonSerializer.Serialize(scope.BusinessIds));
            var actual = new List<Guid>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) actual.Add(reader.GetGuid(0));
            Assert.Equal(scope.BusinessIds.Order(), actual.Order());
        }
    }
}
