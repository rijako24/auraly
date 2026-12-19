using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class AccountingConfigurationReadinessTests
{
    [Theory]
    [InlineData("0.1.1-rc106")]
    [InlineData("0.1.1-rc107")]
    public async Task Withholding_upgrade_matches_provisioning_and_keeps_existing_options_on_retry(string version)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(ServerSliceFixture.FindRepositoryRoot(),
            "database", "Auraly.Database", "Scripts", "Releases", version, "post.sql"));
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT TOP (0) * INTO #ExistingOptions FROM [reference].[Options];
            ALTER TABLE #ExistingOptions ADD PRIMARY KEY (OptionId);
            CREATE UNIQUE INDEX UX_CatalogCode ON #ExistingOptions(CatalogCode, Code);
            """, connection);
        await command.ExecuteNonQueryAsync();

        var upgrade = script.Replace("[reference].[Options]", "#ExistingOptions", StringComparison.Ordinal);
        command.CommandText = upgrade;
        await command.ExecuteNonQueryAsync();
        command.CommandText = """
            SELECT COUNT(*) FROM #ExistingOptions;
            SELECT OptionId,CatalogCode,Code,Label,IsActive,SortOrder FROM #ExistingOptions
            EXCEPT SELECT OptionId,CatalogCode,Code,Label,IsActive,SortOrder FROM [reference].[Options]
                WHERE CatalogCode=N'counterparty-withholding-mode';
            """;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(4, reader.GetInt32(0));
            Assert.True(await reader.NextResultAsync());
            Assert.False(await reader.ReadAsync());
        }

        command.CommandText = """
            UPDATE #ExistingOptions SET Label=N'Conservar' WHERE Code=N'Always';
            DELETE FROM #ExistingOptions WHERE Code=N'AboveBase';
            """;
        await command.ExecuteNonQueryAsync();
        command.CommandText = upgrade;
        await command.ExecuteNonQueryAsync();
        await command.ExecuteNonQueryAsync();
        command.CommandText = "SELECT COUNT(*) FROM #ExistingOptions WHERE Code<>N'Always' OR Label=N'Conservar'";
        Assert.Equal(4, (int)(await command.ExecuteScalarAsync())!);
    }
}
