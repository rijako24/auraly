using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Auraly.Platform.Domain.Entities;
using Auraly.Platform.Domain.Repositories;
using Auraly.Platform.Infrastructure.Data;
using System.Text.Json;

namespace Auraly.Platform.Infrastructure.Repositories;

public class TenantRepository : ITenantRepository
{
    private readonly ApplicationDbContext _context;

    public TenantRepository(ApplicationDbContext context) => _context = context;

    public async Task<Tenant?> GetByIdAsync(Guid tenantId, CancellationToken ct = default)
    {
        var tenant = await _context.Tenants
            .Include(t => t.Businesses)
            .Include(t => t.AppUsers)
            .FirstOrDefaultAsync(t => t.TenantId == tenantId, ct);
        if (tenant is not null) await LoadDeviceCountAsync(tenant, ct);
        if (tenant is not null) await LoadLegalIdentityAsync(tenant, ct);
        return tenant;
    }

    public Task<TenantPrintBrandingProfile?> GetPrintBrandingProfileAsync(
        Guid tenantId, CancellationToken ct = default) => _context.Database
        .SqlQuery<TenantPrintBrandingProfile>($"""
            SELECT tenant.TenantId,tenant.Name,profile.LegalName,profile.Nit,
                   profile.VerificationDigit,profile.PrimaryBusinessId,profile.LogoMediaRef
            FROM dbo.Tenants tenant
            LEFT JOIN dbo.TenantLegalProfiles profile ON profile.TenantId=tenant.TenantId
            WHERE tenant.TenantId={tenantId}
            """).SingleOrDefaultAsync(ct);

    public Task<Tenant?> GetByIdForCapacityUpdateAsync(Guid tenantId, CancellationToken ct = default) =>
        _context.Tenants
            .FromSqlInterpolated($"SELECT * FROM dbo.Tenants WITH (UPDLOCK,HOLDLOCK) WHERE TenantId={tenantId}")
            .SingleOrDefaultAsync(ct);

    public async Task<(IReadOnlyList<TenantPageItem> Items, int TotalCount)> GetPagedAsync(int page, int pageSize, string? search, CancellationToken ct = default)
    {
        var query = _context.Tenants.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var value = search.Trim().ToLower();
            query = query.Where(t => t.Name.ToLower().Contains(value) || t.Email.ToLower().Contains(value));
        }

        var totalCount = await query.CountAsync(ct);
        var items = await query.OrderBy(t => t.Name).ThenBy(t => t.TenantId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(tenant => new TenantPageItem(tenant, tenant.Businesses.Count,
                tenant.Businesses.Count(business => business.IsActive), tenant.AppUsers.Count(user => user.IsActive)))
            .ToListAsync(ct);
        if (items.Count == 0) return (items, totalCount);

        var tenantIds = JsonSerializer.Serialize(items.Select(item => item.Tenant.TenantId));
        var deviceCounts = await _context.Database.SqlQuery<TenantDeviceCount>($"""
            SELECT devices.TenantId,COUNT(*) AS ActiveDevices
            FROM OPENJSON({tenantIds}) WITH (TenantId uniqueidentifier '$') requested
            JOIN dbo.EnrolledDevices devices ON devices.TenantId=requested.TenantId AND devices.IsActive=1
            GROUP BY devices.TenantId
            """).ToDictionaryAsync(row => row.TenantId, row => row.ActiveDevices, ct);
        foreach (var item in items) item.Tenant.ActiveEnrolledDeviceCount = deviceCounts.GetValueOrDefault(item.Tenant.TenantId);
        return (items, totalCount);
    }

    private sealed record TenantDeviceCount(Guid TenantId, int ActiveDevices);

    private async Task LoadDeviceCountAsync(Tenant tenant, CancellationToken ct)
    {
        tenant.ActiveEnrolledDeviceCount = await _context.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM dbo.EnrolledDevices WHERE TenantId={tenant.TenantId} AND IsActive=1")
            .SingleAsync(ct);
    }

    private async Task LoadLegalIdentityAsync(Tenant tenant, CancellationToken ct)
    {
        var profile = await _context.Database.SqlQuery<LegalIdentityRow>($"""
            SELECT LegalName,Nit,VerificationDigit,EntityType,IdentificationTypeCode,
                   PrimaryBusinessId,LogoMediaRef
            FROM dbo.TenantLegalProfiles WHERE TenantId={tenant.TenantId}
            """).SingleOrDefaultAsync(ct);
        tenant.LegalName = profile?.LegalName;
        tenant.Nit = profile?.Nit;
        tenant.VerificationDigit = profile?.VerificationDigit;
        tenant.EntityType = profile?.EntityType;
        tenant.IdentificationTypeCode = profile?.IdentificationTypeCode;
        tenant.PrimaryBusinessId = profile?.PrimaryBusinessId;
        tenant.LogoMediaRef = profile?.LogoMediaRef;
    }

    public async Task<bool> UpdateLegalIdentityAsync(Guid tenantId, string legalName, string identification,
        string? verificationDigit, string entityType, string identificationTypeCode,
        DateTimeOffset now, CancellationToken ct = default)
    {
        var normalizedIdentification = new string(identification.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        var affected = await _context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE dbo.TenantLegalProfiles
            SET LegalName={legalName},Nit={identification},NormalizedNit={normalizedIdentification},
                VerificationDigit={verificationDigit},EntityType={entityType},
                IdentificationTypeCode={identificationTypeCode},UpdatedAt={now}
            WHERE TenantId={tenantId};
            """, ct);
        return affected == 1;
    }

    public async Task<bool> UpdateLogoAsync(Guid tenantId, string logoMediaRef, DateTimeOffset now,
        CancellationToken ct = default) =>
        await _context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE dbo.TenantLegalProfiles SET LogoMediaRef={logoMediaRef},UpdatedAt={now}
            WHERE TenantId={tenantId};
            """, ct) == 1;

    public async Task<IReadOnlyList<TenantFiscalCertificateExpiry>> GetFiscalCertificateExpirationsAsync(
        DateTimeOffset? expiresOnOrBefore = null, CancellationToken ct = default,
        IReadOnlyCollection<Guid>? tenantIds = null)
    {
        if (tenantIds is { Count: 0 }) return [];
        var connection = (SqlConnection)_context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT tenantValue.TenantId,tenantValue.Name,MIN(configuration.ValidTo) AS ValidTo
            FROM dbo.Tenants tenantValue
            JOIN dbo.Businesses businessValue ON businessValue.TenantId=tenantValue.TenantId
            JOIN dbo.FiscalIssuerConfigurations configuration
              ON configuration.BusinessId=businessValue.BusinessId AND configuration.IsActive=1
            WHERE configuration.ValidTo IS NOT NULL
              AND (@TenantIds IS NULL OR tenantValue.TenantId IN (
                  SELECT TenantId FROM OPENJSON(@TenantIds) WITH (TenantId uniqueidentifier '$')))
            GROUP BY tenantValue.TenantId,tenantValue.Name
            HAVING @ExpiresOnOrBefore IS NULL OR MIN(configuration.ValidTo)<=@ExpiresOnOrBefore
            ORDER BY ValidTo,tenantValue.Name;
            """, connection);
        command.Parameters.AddWithValue("@ExpiresOnOrBefore",
            (object?)expiresOnOrBefore ?? DBNull.Value);
        command.Parameters.Add("@TenantIds", System.Data.SqlDbType.NVarChar, -1).Value =
            tenantIds is null ? DBNull.Value : JsonSerializer.Serialize(tenantIds);
        var values = new List<TenantFiscalCertificateExpiry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            values.Add(new(reader.GetGuid(0), reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2)));
        return values;
    }

    public Task<bool> IsReferenceOptionActiveAsync(string catalogCode, string code,
        CancellationToken ct = default) => _context.Database
        .SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM reference.Options
            WHERE CatalogCode={catalogCode} AND Code={code} AND IsActive=1
            """).AnyAsync(value => value > 0, ct);

    private sealed record LegalIdentityRow(string LegalName, string Nit, string? VerificationDigit,
        string EntityType, string IdentificationTypeCode, Guid PrimaryBusinessId, string? LogoMediaRef);

    public Task RevokeActiveAuthenticationSessionsAsync(Guid tenantId, DateTimeOffset now, CancellationToken ct = default) =>
        _context.Database.ExecuteSqlInterpolatedAsync($@"
            UPDATE dbo.AuthenticationSessions
            SET Status=N'Revoked', RevokedAt={now}, RevocationReason=N'TenantDeactivated', UpdatedAt={now}
            WHERE TenantId={tenantId} AND Status=N'Active';", ct);

    public async Task AddAsync(Tenant tenant, CancellationToken ct = default) => await _context.Tenants.AddAsync(tenant, ct);
    public void Update(Tenant tenant) => _context.Tenants.Update(tenant);
}
