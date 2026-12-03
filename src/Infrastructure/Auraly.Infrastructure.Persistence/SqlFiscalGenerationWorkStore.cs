using System.Data;
using System.Security.Cryptography;
using Auraly.Application.Fiscal;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Sales;
using Auraly.Commerce.Payroll.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed class SqlFiscalGenerationWorkStore(
    SqlServerConnectionFactory connections,
    IAuralyIdGenerator ids) : IFiscalGenerationWorkStore
{
    private const string SourceReadyPredicate = """
        (fiscal.SourceDocumentType NOT IN (N'SalesInvoice',N'GoodsReceipt',N'GoodsReceiptCostDocument')
         OR fiscal.SourceDocumentType=N'SalesInvoice' AND sale.ProcessingStatus=N'Completed'
         OR fiscal.SourceDocumentType=N'GoodsReceipt' AND EXISTS (
              SELECT 1 FROM dbo.GoodsReceipts receipt
              WHERE receipt.GoodsReceiptId=p.DocumentId AND receipt.BusinessId=p.BusinessId
                AND receipt.Status=N'Processed')
         OR fiscal.SourceDocumentType=N'GoodsReceiptCostDocument' AND EXISTS (
              SELECT 1 FROM purchasing.GoodsReceiptCostDocuments cost
              JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=cost.GoodsReceiptId
                AND receipt.BusinessId=p.BusinessId
              WHERE cost.CostDocumentId=p.DocumentId AND cost.SourceEntryId IS NULL AND receipt.Status=N'Processed'))
        """;

    public async Task<IReadOnlyList<(Guid BusinessId, Guid DocumentId)>> ClaimQuotaRecoverySignalsAsync(
        DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand($"""
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            ;WITH due AS
            (
                SELECT TOP (32) p.DocumentId
                FROM dbo.FiscalDocumentProcesses p WITH(UPDLOCK,READPAST,READCOMMITTEDLOCK)
                JOIN dbo.FiscalDocuments fiscal ON fiscal.DocumentId=p.DocumentId AND fiscal.BusinessId=p.BusinessId
                JOIN dbo.Businesses business ON business.BusinessId=p.BusinessId AND business.IsActive=1
                CROSS APPLY billing.TenantDianQuotaSnapshot(business.TenantId,@Now) quota
                LEFT JOIN dbo.SalesDocuments sale ON sale.DocumentId=p.DocumentId AND sale.BusinessId=p.BusinessId
                WHERE p.Status=N'BlockedByQuota' AND quota.HasQuota=1
                  AND p.FiscalIssuerConfigurationId IS NOT NULL AND {SourceReadyPredicate}
                  AND (p.NextAttemptAt IS NULL OR p.NextAttemptAt<=@Now)
                  AND (p.LockedAt IS NULL OR p.LockedAt<DATEADD(minute,-2,@Now))
                ORDER BY p.QuotaBlockedAt,p.DocumentId
            )
            UPDATE p SET NextAttemptAt=DATEADD(minute,2,@Now)
            OUTPUT inserted.BusinessId,inserted.DocumentId
            FROM dbo.FiscalDocumentProcesses p JOIN due ON due.DocumentId=p.DocumentId;
            """, connection);
        command.Parameters.AddWithValue("@Now", now);
        var result = new List<(Guid BusinessId, Guid DocumentId)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add((reader.GetGuid(0), reader.GetGuid(1)));
        return result;
    }

    public async Task<FiscalGenerationWorkItem?> AcquireAsync(
        Guid businessId, Guid requestedDocumentId, string workerId,
        DateTimeOffset acquiredAt, TimeSpan lease,
        CancellationToken cancellationToken)
    {
        var acquireSql = $"""
            DECLARE @Document TABLE(DocumentId uniqueidentifier NOT NULL,Status nvarchar(48) NOT NULL);
            ;WITH candidate AS
            (
                SELECT p.DocumentId
                FROM dbo.FiscalDocumentProcesses p WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
                JOIN dbo.FiscalDocuments fiscal ON fiscal.DocumentId=p.DocumentId
                  AND fiscal.BusinessId=p.BusinessId
                LEFT JOIN dbo.SalesDocuments sale ON sale.DocumentId=p.DocumentId
                  AND sale.BusinessId=p.BusinessId
                WHERE p.DocumentId=@DocumentId AND p.BusinessId=@BusinessId
                  AND p.Status IN (@PendingGeneration, @BlockedByQuota)
                  AND (p.Status=@PendingGeneration OR EXISTS (
                      SELECT 1 FROM dbo.Businesses business
                      CROSS APPLY billing.TenantDianQuotaSnapshot(business.TenantId,@AcquiredAt) quota
                      WHERE business.BusinessId=p.BusinessId AND business.IsActive=1 AND quota.HasQuota=1))
                  AND p.FiscalIssuerConfigurationId IS NOT NULL
                  AND {SourceReadyPredicate}
                  AND (p.Status=@BlockedByQuota OR p.NextAttemptAt IS NULL OR p.NextAttemptAt <= @AcquiredAt)
                  AND (p.LockedAt IS NULL OR p.LockedAt < @LeaseExpiredAt)
            )
            UPDATE p
            SET LockedAt=@AcquiredAt, LockedBy=@WorkerId,
                AttemptCount=AttemptCount+1, UpdatedAt=@AcquiredAt
            OUTPUT inserted.DocumentId,inserted.Status INTO @Document
            FROM dbo.FiscalDocumentProcesses p
            INNER JOIN candidate c ON c.DocumentId=p.DocumentId;
            SELECT claimed.DocumentId,claimed.Status,fiscal.FiscalDocumentType
            FROM @Document claimed JOIN dbo.FiscalDocuments fiscal ON fiscal.DocumentId=claimed.DocumentId;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);
        Guid? documentId = null;
        string? blockedDocumentKind = null;
        await using (var command = new SqlCommand(acquireSql, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", requestedDocumentId);
            command.Parameters.AddWithValue("@BusinessId", businessId);
            command.Parameters.AddWithValue("@PendingGeneration", FiscalDocumentStatusCodes.PendingGeneration);
            command.Parameters.AddWithValue("@BlockedByQuota", FiscalDocumentStatusCodes.BlockedByQuota);
            command.Parameters.AddWithValue("@AcquiredAt", acquiredAt);
            command.Parameters.AddWithValue("@LeaseExpiredAt", acquiredAt - lease);
            command.Parameters.AddWithValue("@WorkerId", workerId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                documentId = reader.GetGuid(0);
                if (reader.GetString(1) == FiscalDocumentStatusCodes.BlockedByQuota)
                    blockedDocumentKind = reader.GetString(2);
            }
        }

        if (documentId is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        if (blockedDocumentKind is not null)
        {
            if (!await SqlDianDocumentQuota.TryReserveAsync(connection, transaction, businessId,
                documentId.Value, blockedDocumentKind, acquiredAt, cancellationToken, returnFalseWhenInactive: true))
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }
            await using var resume = new SqlCommand("""
                UPDATE dbo.FiscalDocumentProcesses SET Status=@PendingGeneration,NextAttemptAt=NULL
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId AND LockedBy=@WorkerId;
                """, connection, transaction);
            resume.Parameters.AddWithValue("@DocumentId", documentId.Value);
            resume.Parameters.AddWithValue("@BusinessId", businessId);
            resume.Parameters.AddWithValue("@WorkerId", workerId);
            resume.Parameters.AddWithValue("@PendingGeneration", FiscalDocumentStatusCodes.PendingGeneration);
            if (await resume.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new DBConcurrencyException("No se pudo reanudar el documento con cupo DIAN reservado.");
        }
        var work = await LoadAsync(connection, transaction, documentId.Value, workerId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return work;
    }

    public async Task<DateTimeOffset?> GetResumeAtAsync(
        Guid businessId,
        Guid documentId,
        DateTimeOffset checkedAt,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT p.NextAttemptAt,p.LockedAt
            FROM dbo.FiscalDocumentProcesses p
            JOIN dbo.FiscalDocuments fiscal ON fiscal.DocumentId=p.DocumentId
              AND fiscal.BusinessId=p.BusinessId
            LEFT JOIN dbo.SalesDocuments sale ON sale.DocumentId=p.DocumentId
              AND sale.BusinessId=p.BusinessId
            WHERE p.DocumentId=@DocumentId AND p.BusinessId=@BusinessId
              AND p.Status=@PendingGeneration
              AND {SourceReadyPredicate}
              AND p.FiscalIssuerConfigurationId IS NOT NULL;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue(
            "@PendingGeneration",
            FiscalDocumentStatusCodes.PendingGeneration);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;

        var resumeAt = checkedAt.AddSeconds(1);
        if (!reader.IsDBNull(0))
        {
            var nextAttemptAt = reader.GetFieldValue<DateTimeOffset>(0);
            if (nextAttemptAt > resumeAt) resumeAt = nextAttemptAt;
        }
        if (!reader.IsDBNull(1))
        {
            var leaseExpiresAt = reader.GetFieldValue<DateTimeOffset>(1).Add(lease);
            if (leaseExpiresAt > resumeAt) resumeAt = leaseExpiresAt.AddSeconds(1);
        }
        return resumeAt;
    }

    public async Task CompleteAsync(FiscalGenerationWorkItem work,
        FiscalGeneratedArtifacts artifacts, CancellationToken cancellationToken)
    {
        ValidateHash(artifacts.UnsignedXml, artifacts.UnsignedSha256Hex);
        ValidateHash(artifacts.SignedXml, artifacts.SignedSha256Hex);
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        var artifactVersion = await NextGenerationArtifactVersionAsync(
            connection, transaction, work.DocumentId, cancellationToken);
        await InsertArtifactAsync(connection, transaction, work.DocumentId,
            FiscalArtifactTypeCodes.UnsignedXml, artifacts.UnsignedXml,
            artifacts.UnsignedSha256Hex, $"{work.FiscalNumber}.xml",
            artifacts, artifactVersion, artifacts.GeneratedAt, cancellationToken);
        await InsertArtifactAsync(connection, transaction, work.DocumentId,
            FiscalArtifactTypeCodes.SignedXml, artifacts.SignedXml,
            artifacts.SignedSha256Hex, $"{work.FiscalNumber}-signed.xml",
            artifacts, artifactVersion, artifacts.SignedAt, cancellationToken);
        const string sql = """
            UPDATE dbo.FiscalDocumentProcesses
            SET Status=@Status, GeneratedAt=@GeneratedAt, SignedAt=@SignedAt,
                NextAttemptAt=@SignedAt, LockedAt=NULL, LockedBy=NULL,
                LastErrorCode=NULL, LastErrorMessage=NULL, UpdatedAt=@SignedAt
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId
              AND LockedBy=@WorkerId AND Status=@PendingGeneration;
            UPDATE dbo.FiscalDocuments
            SET UniqueCode=@UniqueCode,FiscalStatus=@Status,UpdatedAt=@SignedAt
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
            UPDATE dbo.SalesReturnFiscalSnapshots
            SET UniqueCode=@UniqueCode,QrPayload=@QrPayload
            WHERE DocumentId=@DocumentId AND @FiscalDocumentType=N'CreditNote';
            UPDATE fiscal.FiscalSaleCorrections
            SET FiscalStatus=@Status
            WHERE CorrectionId=@DocumentId AND BusinessId=@BusinessId
              AND @FiscalDocumentType=N'CreditNote';
            UPDATE dbo.SalesDebitNoteFiscalSnapshots
            SET UniqueCode=@UniqueCode,QrPayload=@QrPayload
            WHERE DocumentId=@DocumentId AND @FiscalDocumentType=N'DebitNote';
            UPDATE fiscal.PurchaseSupportFiscalSnapshots
            SET UniqueCode=@UniqueCode,QrPayload=@QrPayload
            WHERE DocumentId=@DocumentId AND @FiscalDocumentType IN(N'SupportDocument',N'SupportDocumentAdjustment');
            UPDATE payroll.ElectronicDocuments
            SET Status=N'Queued'
            WHERE FiscalDocumentId=@DocumentId AND BusinessId=@BusinessId
              AND @FiscalDocumentType=N'ElectronicPayroll';
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@Status", FiscalDocumentStatusCodes.PendingSubmission);
        command.Parameters.AddWithValue("@PendingGeneration", FiscalDocumentStatusCodes.PendingGeneration);
        command.Parameters.AddWithValue("@GeneratedAt", artifacts.GeneratedAt);
        command.Parameters.AddWithValue("@SignedAt", artifacts.SignedAt);
        command.Parameters.AddWithValue("@DocumentId", work.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", work.BusinessId);
        command.Parameters.AddWithValue("@WorkerId", work.WorkerId);
        command.Parameters.AddWithValue("@UniqueCode", artifacts.UniqueCode);
        command.Parameters.AddWithValue("@QrPayload", artifacts.QrPayload);
        command.Parameters.AddWithValue("@FiscalDocumentType", work.FiscalDocumentType);
        var expectedRows = work.FiscalDocumentType is
            FiscalDocumentTypeCodes.CreditNote or FiscalDocumentTypeCodes.DebitNote or
            FiscalDocumentTypeCodes.SupportDocument or
            FiscalDocumentTypeCodes.SupportDocumentAdjustment or
            FiscalDocumentTypeCodes.ElectronicPayroll ? 3 : 2;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != expectedRows)
            throw new InvalidOperationException(
                "The fiscal generation lease is no longer owned by this worker.");
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task FailAsync(FiscalGenerationWorkItem work, string status,
        string errorCode, string errorMessage, DateTimeOffset failedAt,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE dbo.FiscalDocumentProcesses
            SET Status=@Status, LastErrorCode=@ErrorCode, LastErrorMessage=@ErrorMessage,
                LockedAt=NULL, LockedBy=NULL, NextAttemptAt=NULL, UpdatedAt=@FailedAt
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId AND LockedBy=@WorkerId;
            UPDATE dbo.FiscalDocuments
            SET FiscalStatus=@Status,UpdatedAt=@FailedAt
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
            UPDATE dbo.SalesDocuments
            SET FiscalStatus=@Status
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId
              AND @FiscalDocumentType=N'Invoice';
            UPDATE dbo.SalesReturns
            SET FiscalStatus=@Status
            WHERE ReturnId=@DocumentId AND BusinessId=@BusinessId
              AND @FiscalDocumentType=N'CreditNote';
            UPDATE fiscal.FiscalSaleCorrections
            SET FiscalStatus=@Status
            WHERE CorrectionId=@DocumentId AND BusinessId=@BusinessId
              AND @FiscalDocumentType=N'CreditNote';
            UPDATE dbo.SalesDebitNotes
            SET FiscalStatus=@Status
            WHERE DebitNoteId=@DocumentId AND BusinessId=@BusinessId
              AND @FiscalDocumentType=N'DebitNote';
            UPDATE payroll.ElectronicDocuments
            SET Status=N'Failed'
            WHERE FiscalDocumentId=@DocumentId AND BusinessId=@BusinessId
              AND @FiscalDocumentType=N'ElectronicPayroll';
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@Status", status);
        command.Parameters.AddWithValue("@ErrorCode", Limit(errorCode, 128));
        command.Parameters.AddWithValue("@ErrorMessage", Limit(errorMessage, 2000));
        command.Parameters.AddWithValue("@FailedAt", failedAt);
        command.Parameters.AddWithValue("@DocumentId", work.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", work.BusinessId);
        command.Parameters.AddWithValue("@WorkerId", work.WorkerId);
        command.Parameters.AddWithValue("@FiscalDocumentType", work.FiscalDocumentType);
        var expectedRows = work.FiscalDocumentType is FiscalDocumentTypeCodes.SupportDocument or
            FiscalDocumentTypeCodes.SupportDocumentAdjustment ||
            work.IsFiscalHabilitation ? 2 : 3;
        var failedRows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (failedRows != expectedRows)
            throw new InvalidOperationException("The fiscal generation failure could not release its lease.");
        await SqlFiscalStatusSynchronizationOutbox.InsertAsync(
            connection, transaction, ids, work.BusinessId, failedAt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<FiscalGenerationWorkItem> LoadAsync(
        SqlConnection connection, SqlTransaction transaction, Guid documentId,
        string workerId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.BusinessId,fd.FiscalDocumentType,fd.FiscalNumber,
                   s.SnapshotJson,credit.SnapshotJson,
                   c.FiscalIssuerConfigurationId, c.SupplierTaxId, c.SupplierCheckDigit,
                   c.LegalName, COALESCE(c.TradeName,c.LegalName), c.TaxLevelCode,
                   c.TaxSchemeId, c.TaxSchemeName, c.IdentificationTypeCode,
                   c.CityCode, c.CityName, c.DepartmentName, c.DepartmentCode,
                   c.AddressLine, c.CountryCode, c.CountryName,
                   CASE WHEN fd.FiscalDocumentType IN(N'SupportDocument',N'SupportDocumentAdjustment')
                        THEN COALESCE(c.SupportDocumentSoftwareIdentificationCode,c.SoftwareIdentificationCode)
                        ELSE c.SoftwareIdentificationCode END,
                   CASE WHEN fd.FiscalDocumentType IN(N'SupportDocument',N'SupportDocumentAdjustment')
                        THEN COALESCE(c.SupportDocumentSoftwarePinSecretReference,c.SoftwarePinSecretReference)
                        ELSE c.SoftwarePinSecretReference END,
                   CASE WHEN p.TestSetId IS NOT NULL THEN CONVERT(tinyint,2)
                        ELSE c.Environment END,
                   c.CertificateProvider, c.CertificateKeyReference,
                   c.CertificateThumbprint, c.TechnicalAnnexVersion, c.GeneratorVersion,
                   a.AuthorizationNumber, a.ValidFrom, a.ValidUntil,
                   fs.Prefix, a.AuthorizedRangeStart, a.AuthorizedRangeEnd,
                   debit.SnapshotJson,support.SnapshotJson,
                   payrollDocument.SourceSnapshotJson,serviceSnapshot.SnapshotJson,
                   legalProfile.EntityType,legalProfile.LegalName,
                   legalProfile.Email,legalProfile.Phone,
                   CONVERT(bit,CASE WHEN EXISTS(
                     SELECT 1 FROM dbo.FiscalArtifacts existingArtifact
                     WHERE existingArtifact.DocumentId=p.DocumentId
                       AND existingArtifact.ArtifactType=N'SignedXml')
                     THEN 1 ELSE 0 END)
                   ,CONVERT(bit,CASE WHEN fd.SourceDocumentType=N'FiscalHabilitation'
                     THEN 1 ELSE 0 END),correction.SnapshotJson
            FROM dbo.FiscalDocumentProcesses p
            INNER JOIN dbo.FiscalDocuments fd ON fd.DocumentId=p.DocumentId
            LEFT JOIN dbo.FiscalSnapshots s ON s.DocumentId=p.DocumentId
            LEFT JOIN dbo.SalesReturnFiscalSnapshots credit ON credit.DocumentId=p.DocumentId
            LEFT JOIN fiscal.FiscalSaleCorrections correction
              ON correction.CorrectionId=p.DocumentId
             AND correction.BusinessId=p.BusinessId
            LEFT JOIN dbo.SalesDebitNoteFiscalSnapshots debit ON debit.DocumentId=p.DocumentId
            LEFT JOIN fiscal.PurchaseSupportFiscalSnapshots support ON support.DocumentId=p.DocumentId
            LEFT JOIN payroll.ElectronicDocuments payrollDocument
              ON payrollDocument.FiscalDocumentId=p.DocumentId
            LEFT JOIN sales.SalesDocumentServiceFiscalSnapshots serviceSnapshot
              ON serviceSnapshot.DocumentId=p.DocumentId
            LEFT JOIN dbo.SalesDocuments d ON d.DocumentId=p.DocumentId
            INNER JOIN dbo.FiscalIssuerConfigurations c
                ON c.FiscalIssuerConfigurationId=p.FiscalIssuerConfigurationId
               AND c.BusinessId=p.BusinessId
            INNER JOIN dbo.Businesses configuredBusiness
                ON configuredBusiness.BusinessId=c.BusinessId
            INNER JOIN dbo.TenantLegalProfiles legalProfile
                ON legalProfile.TenantId=configuredBusiness.TenantId
            LEFT JOIN dbo.FiscalAuthorizations a
                ON a.FiscalAuthorizationId=d.FiscalAuthorizationId
               AND a.BusinessId=p.BusinessId
            LEFT JOIN dbo.FiscalSeries fs
                ON fs.SeriesId=d.FiscalSeriesId
               AND fs.FiscalAuthorizationId=a.FiscalAuthorizationId
            WHERE p.DocumentId=@DocumentId AND p.LockedBy=@WorkerId;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@WorkerId", workerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The acquired fiscal document could not be loaded.");
        var businessId = reader.GetGuid(0);
        var documentType = reader.GetString(1);
        var fiscalNumber = reader.GetString(2);
        var sale = reader.IsDBNull(3)
            ? null
            : PosSaleContractSerializer.Deserialize(reader.GetString(3));
        var creditNote = reader.IsDBNull(4)
            ? null
            : SalesReturnCreditNoteSnapshotSerializer.Deserialize(reader.GetString(4));
        var fiscalOnlyCreditNote = reader.IsDBNull(45)
            ? null
            : FiscalOnlyCreditNoteSnapshotSerializer.Deserialize(reader.GetString(45));
        var debitNote = reader.IsDBNull(35)
            ? null
            : SalesDebitNoteFiscalSnapshotSerializer.Deserialize(reader.GetString(35));
        var supportDocument = reader.IsDBNull(36)
            ? null
            : PurchaseSupportFiscalSnapshotSerializer.Deserialize(reader.GetString(36));
        var electronicPayroll = reader.IsDBNull(37)
            ? null
            : PayrollContractSerializer.DeserializeElectronic(reader.GetString(37));
        var serviceInvoice = reader.IsDBNull(38)
            ? null
            : ServiceInvoiceSnapshotSerializer.Deserialize(reader.GetString(38));
        var issuer = new FiscalIssuerWorkConfiguration(
            reader.GetGuid(5), businessId, reader.GetString(6), reader.GetString(7),
            reader.GetString(8), reader.GetString(9), reader.GetString(10),
            reader.GetString(11), reader.GetString(12), reader.GetString(13),
            new PosSaleUblAddressContract(reader.GetString(14), reader.GetString(15),
                reader.GetString(16), reader.GetString(17), reader.GetString(18),
                reader.GetString(19), reader.GetString(20)),
            reader.GetString(21), reader.GetString(22), reader.GetByte(23),
            reader.GetString(24), reader.GetString(25), reader.GetString(26),
            reader.GetString(27), reader.GetString(28), reader.GetString(39),
            reader.GetString(40), reader.GetString(41), reader.GetString(42));
        FiscalAuthorizationWorkConfiguration? authorization = null;
        if (!reader.IsDBNull(29))
            authorization = new FiscalAuthorizationWorkConfiguration(
                reader.GetString(29), DateOnly.FromDateTime(reader.GetDateTime(30)),
                DateOnly.FromDateTime(reader.GetDateTime(31)), reader.GetString(32),
                reader.GetInt64(33), reader.GetInt64(34));
        authorization ??= sale?.UblSnapshot is null ? null :
            new FiscalAuthorizationWorkConfiguration(
                sale.UblSnapshot.Authorization.Number,
                sale.UblSnapshot.Authorization.ValidFrom,
                sale.UblSnapshot.Authorization.ValidUntil,
                sale.UblSnapshot.Authorization.Prefix,
                sale.UblSnapshot.Authorization.RangeStart,
                sale.UblSnapshot.Authorization.RangeEnd);
        return new FiscalGenerationWorkItem(
            documentId, businessId, workerId, documentType, fiscalNumber,
            sale, creditNote, debitNote, issuer,
            authorization ?? (supportDocument is null ? null : new FiscalAuthorizationWorkConfiguration(
                supportDocument.Authorization.Number, supportDocument.Authorization.ValidFrom,
                supportDocument.Authorization.ValidUntil, supportDocument.Authorization.Prefix,
                supportDocument.Authorization.RangeStart, supportDocument.Authorization.RangeEnd)),
            supportDocument, electronicPayroll, serviceInvoice, reader.GetBoolean(43),
            reader.GetBoolean(44), fiscalOnlyCreditNote);
    }

    private async Task InsertArtifactAsync(SqlConnection connection, SqlTransaction transaction,
        Guid documentId, string type, byte[] content, string hashHex, string fileName,
        FiscalGeneratedArtifacts metadata, int artifactVersion, DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO dbo.FiscalArtifacts
            (FiscalArtifactId,DocumentId,ArtifactType,ArtifactVersion,Content,ContentHash,
             ContentType,FileName,TechnicalAnnexVersion,GeneratorVersion,CreatedAt)
            VALUES
            (@Id,@DocumentId,@Type,@ArtifactVersion,@Content,@Hash,'application/xml',@FileName,
             @Annex,@Generator,@CreatedAt);
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@Id", ids.NewId());
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@Type", type);
        command.Parameters.AddWithValue("@ArtifactVersion", artifactVersion);
        command.Parameters.Add("@Content", SqlDbType.VarBinary, -1).Value=content;
        command.Parameters.Add("@Hash", SqlDbType.Binary, 32).Value=Convert.FromHexString(hashHex);
        command.Parameters.AddWithValue("@FileName", fileName);
        command.Parameters.AddWithValue("@Annex", metadata.TechnicalAnnexVersion);
        command.Parameters.AddWithValue("@Generator", metadata.GeneratorVersion);
        command.Parameters.AddWithValue("@CreatedAt", createdAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> NextGenerationArtifactVersionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid documentId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT ISNULL(MAX(ArtifactVersion),0)+1
            FROM dbo.FiscalArtifacts WITH (UPDLOCK,HOLDLOCK)
            WHERE DocumentId=@DocumentId
              AND ArtifactType IN(@UnsignedXml,@SignedXml);
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@UnsignedXml", FiscalArtifactTypeCodes.UnsignedXml);
        command.Parameters.AddWithValue("@SignedXml", FiscalArtifactTypeCodes.SignedXml);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static void ValidateHash(byte[] content, string expected)
    {
        var actual=Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actual), Convert.FromHexString(expected)))
            throw new InvalidOperationException("A fiscal artifact hash does not match its content.");
    }

    private static string Limit(string value, int length) =>
        value.Length <= length ? value : value[..length];
}
