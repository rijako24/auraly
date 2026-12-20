using System.Data;
using Auraly.Commerce.Payroll.Application;
using Auraly.Commerce.Payroll.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Payroll.Infrastructure;

public sealed partial class SqlPayrollStore
{
    private const string InstitutionParty = """
        FROM payroll.Institutions institution
        JOIN dbo.Parties party ON party.TenantId=institution.TenantId AND party.PartyId=institution.PartyId
        CROSS APPLY (VALUES(COALESCE(NULLIF(party.DisplayName,N''),NULLIF(party.LegalName,N''),NULLIF(party.Identification,N'')))) organizationName(Name)
        CROSS APPLY (VALUES(COALESCE(organizationName.Name,CONVERT(nvarchar(36),party.PartyId)),
            CONVERT(bit,CASE WHEN institution.IsActive=1 AND party.IsActive=1 AND organizationName.Name IS NOT NULL THEN 1 ELSE 0 END))) display(Name,IsActive)
        WHERE institution.TenantId=@Tenant AND institution.Kind=@Kind
        """;

    private const string InstitutionProjection = """
        institution.PartyId,institution.Kind,display.Name,party.Identification,display.IsActive,institution.RowVersion
        """;

    public async Task<PayrollHistoryPage<PayrollInstitution>> PageInstitutionsAsync(PayrollUserIdentity user,
        string kind, int page, int pageSize, string? search, bool? isActive, CancellationToken ct)
    {
        const string filter = """
          AND (@Active IS NULL OR display.IsActive=@Active)
          AND (@Search IS NULL OR display.Name LIKE @Search ESCAPE N'~' OR party.Identification LIKE @Search ESCAPE N'~')
        """;
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand($"""
            SELECT COUNT(*) {InstitutionParty} {filter};
            SELECT {InstitutionProjection} {InstitutionParty} {filter}
            ORDER BY display.Name,institution.PartyId OFFSET @Offset ROWS FETCH NEXT @Size ROWS ONLY;
            """, connection);
        BindInstitutionScope(command, user, kind);
        command.Parameters.Add("@Search", SqlDbType.NVarChar, 322).Value = (object?)RunSelectionPattern(search) ?? DBNull.Value;
        command.Parameters.Add("@Active", SqlDbType.Bit).Value = (object?)isActive ?? DBNull.Value;
        command.Parameters.AddWithValue("@Offset", (page - 1) * pageSize);
        command.Parameters.AddWithValue("@Size", pageSize);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var count = reader.GetInt32(0);
        await reader.NextResultAsync(ct);
        var rows = new List<PayrollInstitution>(pageSize);
        while (await reader.ReadAsync(ct)) rows.Add(ReadInstitution(reader));
        return new(rows, page, pageSize, count, (int)Math.Ceiling(count / (double)pageSize));
    }

    public async Task<PayrollInstitution> SaveInstitutionAsync(PayrollUserIdentity user, string kind, Guid partyId,
        SavePayrollInstitutionRequest request, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var command = new SqlCommand($"""
            IF NOT EXISTS(SELECT 1 FROM dbo.Parties WHERE TenantId=@Tenant AND PartyId=@PartyId
                AND PartyType=N'Organization' AND (@Active=0 OR (IsActive=1
                  AND COALESCE(NULLIF(DisplayName,N''),NULLIF(LegalName,N''),NULLIF(Identification,N'')) IS NOT NULL)))
                THROW 51790,N'Selecciona una entidad jurídica activa de esta empresa.',1;
            DECLARE @CurrentVersion binary(8), @CurrentActive bit;
            SELECT @CurrentVersion=RowVersion,@CurrentActive=IsActive
            FROM payroll.Institutions WITH(UPDLOCK,HOLDLOCK)
            WHERE TenantId=@Tenant AND Kind=@Kind AND PartyId=@PartyId;
            IF @CurrentVersion IS NULL AND @Version IS NULL AND @Active=1
                INSERT payroll.Institutions(TenantId,Kind,PartyId,IsActive,UpdatedBy,UpdatedAt)
                VALUES(@Tenant,@Kind,@PartyId,1,@User,SYSUTCDATETIME());
            ELSE IF @CurrentVersion IS NULL OR (@Version IS NULL AND @CurrentActive<>@Active)
                OR (@Version IS NOT NULL AND @CurrentVersion<>@Version)
                THROW 51791,N'La entidad cambió. Actualiza el catálogo antes de guardar.',1;
            ELSE IF @CurrentActive<>@Active
                UPDATE payroll.Institutions SET IsActive=@Active,UpdatedBy=@User,UpdatedAt=SYSUTCDATETIME()
                WHERE TenantId=@Tenant AND Kind=@Kind AND PartyId=@PartyId;
            SELECT {InstitutionProjection} {InstitutionParty} AND institution.PartyId=@PartyId;
            """, connection, transaction);
        BindInstitutionScope(command, user, kind);
        command.Parameters.AddWithValue("@PartyId", partyId);
        command.Parameters.AddWithValue("@Active", request.IsActive);
        command.Parameters.AddWithValue("@User", user.UserId);
        command.Parameters.Add("@Version", SqlDbType.Binary, 8).Value = (object?)request.RowVersion ?? DBNull.Value;
        try
        {
            PayrollInstitution updated;
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct))
                    throw new PayrollConflictException("No fue posible recuperar la entidad guardada.");
                updated = ReadInstitution(reader);
            }
            await transaction.CommitAsync(ct);
            return updated;
        }
        catch (SqlException error) when (error.Number == 51790) { throw new PayrollValidationException(error.Message); }
        catch (SqlException error) when (error.Number == 51791) { throw new PayrollConflictException(error.Message); }
    }

    private static void BindInstitutionScope(SqlCommand command, PayrollUserIdentity user, string kind)
    {
        command.Parameters.AddWithValue("@Tenant", user.TenantId);
        command.Parameters.Add("@Kind", SqlDbType.NVarChar, 16).Value = kind;
    }

    private static PayrollInstitution ReadInstitution(SqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetBoolean(4), (byte[])reader[5]);
}
