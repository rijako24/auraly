using Auraly.Commerce.Accounting.Infrastructure;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Auraly.Application.DocumentProcessing;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.DocumentProcessing;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Sales;
using Auraly.Domain.Inventory;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed class SqlSalesReturnDocumentHandler(
    SqlDocumentProcessingSessionAccessor sessions,
    IAuralyIdGenerator ids,
    SqlInventoryLedgerWriter inventoryWriter,
    TimeProvider timeProvider) : IConfirmedDocumentHandler
{
    public string DocumentType => SalesReturnDocumentTypes.SalesReturn;

    public async Task HandleAsync(
        ConfirmedDocument document,
        CancellationToken cancellationToken)
    {
        var value = SalesReturnContractSerializer.Deserialize(document.Payload);
        if (value.ReturnId != document.DocumentId.Value ||
            value.BusinessId != document.BusinessId.Value ||
            value.TenantId != document.TenantId.Value)
            throw new InvalidOperationException(
                "The sales return envelope does not match its payload.");
        var session = sessions.Current;
        _ = await inventoryWriter.PostBatchAsync(session,
            value.Lines.Where(line => line.InventoryDisposition == ReturnInventoryDispositions.Sellable)
                .OrderBy(line => line.LineNumber).Select(line => new InventoryLedgerPosting(
                    value.BusinessId, value.WarehouseId, line.ProductId, value.ReturnId,
                    SalesReturnDocumentTypes.SalesReturn, line.LineNumber, "SalesReturn",
                    line.Quantity, line.RecognizedUnitCost, InventoryValuationMode.WeightedAverageReceipt,
                    value.ReturnedAt, OriginReference: new(value.OriginalDocumentId,null,line.OriginalLineNumber,"Sale")))
                .ToArray(), cancellationToken);
        await InsertFiscalWorkAsync(session, value, cancellationToken);
        await SqlAccountingPostingJobWriter.InsertAsync(
            session.Connection, session.Transaction, document, value.ReturnedAt, ids, timeProvider, cancellationToken,
            AccountingJobRequirement.PreserveCommercialEffects);
        await SqlSalesReportingJobWriter.InsertAsync(
            session, document, ids, timeProvider, cancellationToken);
        await InsertOutboxAsync(session, value, document.Payload, cancellationToken);
        await MarkProcessedAsync(session, value, cancellationToken);
    }

    internal const string FiscalSourceJoins = """
        LEFT JOIN dbo.FiscalSnapshots original ON original.DocumentId=sale.DocumentId
        LEFT JOIN dbo.FiscalAuthorizations fiscalAuthorization
          ON fiscalAuthorization.FiscalAuthorizationId=sale.FiscalAuthorizationId
         AND fiscalAuthorization.BusinessId=sale.BusinessId
        OUTER APPLY
        (
          SELECT TOP (1) configuration.FiscalIssuerConfigurationId,configuration.Environment
          FROM dbo.FiscalIssuerConfigurations configuration
          WHERE configuration.BusinessId=sale.BusinessId
            AND configuration.IsActive=1
            AND configuration.ValidFrom<=@IssuedAt
            AND (configuration.ValidTo IS NULL OR configuration.ValidTo>@IssuedAt)
          ORDER BY configuration.Version DESC
        ) c
        """;

    internal const string MissingFiscalSourceMessage =
        "La factura electrónica requiere sus datos fiscales originales y una configuración vigente del emisor para generar la nota crédito.";

    private async Task InsertFiscalWorkAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        SalesReturnDocumentPayload value,
        CancellationToken cancellationToken)
    {
        const string loadSql = $"""
            SELECT sale.DocumentType,original.SnapshotJson,c.FiscalIssuerConfigurationId,c.Environment,
                   fiscalAuthorization.QrValidationUrl
            FROM dbo.SalesDocuments sale
            {FiscalSourceJoins}
            WHERE sale.DocumentId=@OriginalDocumentId AND sale.BusinessId=@BusinessId;
            """;
        string originalJson;
        Guid issuerConfigurationId;
        int environment;
        string qrValidationUrl;
        await using (var load = new SqlCommand(
            loadSql, session.Connection, session.Transaction))
        {
            load.Parameters.AddWithValue("@BusinessId", value.BusinessId);
            load.Parameters.AddWithValue("@OriginalDocumentId", value.OriginalDocumentId);
            load.Parameters.AddWithValue("@IssuedAt", value.ReturnedAt);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("No se encontró la venta original para procesar la devolución.");
            if (reader.GetString(0) == "SalesReceipt") return;
            if (reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(4))
                throw new InvalidOperationException(MissingFiscalSourceMessage);
            originalJson = reader.GetString(1);
            issuerConfigurationId = reader.GetGuid(2);
            environment = reader.GetByte(3);
            qrValidationUrl = reader.GetString(4);
        }

        var original = PosSaleContractSerializer.Deserialize(originalJson);
        var originalUbl = original.UblSnapshot
            ?? throw new InvalidOperationException(
                "The original invoice has no immutable UBL metadata for its credit note.");
        var originalMetadata = originalUbl.Lines.ToDictionary(line => line.LineNumber);
        var originalFiscal = original.FiscalSnapshot
            ?? throw new InvalidOperationException(
                "The original document is not an electronic invoice.");
        var lineMetadata = value.Lines.Select(line =>
        {
            if (!originalMetadata.TryGetValue(line.OriginalLineNumber, out var metadata))
                throw new InvalidOperationException(
                    $"The original fiscal snapshot has no metadata for line {line.OriginalLineNumber}.");
            return new CreditNoteLineMetadata(
                line.LineNumber, metadata.ProductCode, metadata.ProductCodeScheme,
                metadata.UnitCode, metadata.TaxName);
        }).ToArray();
        var snapshot = new SalesReturnCreditNoteSnapshot(
            value, issuerConfigurationId, value.DocumentNumber, originalUbl.CurrencyCode,
            environment, qrValidationUrl, originalUbl.Customer,
            originalFiscal.FiscalNumber, originalFiscal.Cufe,
            Auraly.Fiscal.Core.DianFiscalDateTime.DateInColombia(originalFiscal.IssuedAt),
            lineMetadata);
        var snapshotJson = SalesReturnCreditNoteSnapshotSerializer.Serialize(snapshot);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson));
        var now = timeProvider.GetUtcNow();

        const string insertSql = """
            INSERT dbo.FiscalDocuments
              (DocumentId,BusinessId,SourceDocumentType,FiscalDocumentType,
               AuralyDocumentNumber,FiscalNumber,UniqueCodeType,UniqueCode,
               IssuedAt,FiscalStatus,CreatedAt,UpdatedAt)
            VALUES(@DocumentId,@BusinessId,N'SalesReturn',N'CreditNote',
               @Number,@Number,N'CUDE',NULL,@IssuedAt,@Status,@Now,@Now);
            INSERT dbo.SalesReturnFiscalSnapshots
              (DocumentId,SnapshotJson,PayloadHash,Environment,CreatedAt)
            VALUES(@DocumentId,@SnapshotJson,@Hash,@Environment,@Now);
            INSERT dbo.FiscalDocumentProcesses
              (DocumentId,BusinessId,FiscalIssuerConfigurationId,Status,
               AttemptCount,CreatedAt,UpdatedAt)
            VALUES(@DocumentId,@BusinessId,@IssuerId,@Status,0,@Now,@Now);
            UPDATE dbo.SalesReturns SET FiscalStatus=@Status
            WHERE ReturnId=@DocumentId AND BusinessId=@BusinessId;
            """;
        await using var insert = new SqlCommand(
            insertSql, session.Connection, session.Transaction);
        insert.Parameters.AddWithValue("@DocumentId", value.ReturnId);
        insert.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        insert.Parameters.AddWithValue("@Number", value.DocumentNumber);
        insert.Parameters.AddWithValue("@IssuedAt", value.ReturnedAt);
        insert.Parameters.AddWithValue("@Status", FiscalDocumentStatusCodes.PendingGeneration);
        insert.Parameters.AddWithValue("@Now", now);
        insert.Parameters.AddWithValue("@SnapshotJson", snapshotJson);
        insert.Parameters.Add("@Hash", SqlDbType.Binary, 32).Value = hash;
        insert.Parameters.AddWithValue("@Environment", environment);
        insert.Parameters.AddWithValue("@IssuerId", issuerConfigurationId);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 4)
            throw new InvalidOperationException(
                "The sales return fiscal work was not persisted atomically.");
    }

    private async Task InsertOutboxAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        SalesReturnDocumentPayload value,
        string payload,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT dbo.ServerOutboxMessages
              (MessageId,DocumentId,DocumentType,Type,Payload,OccurredAt)
            VALUES(@Id,@DocumentId,N'SalesReturn',N'sales.return.processed',@Payload,@Now);
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@Id", ids.NewId());
        command.Parameters.AddWithValue("@DocumentId", value.ReturnId);
        command.Parameters.AddWithValue("@Payload", payload);
        command.Parameters.AddWithValue("@Now", timeProvider.GetUtcNow());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task MarkProcessedAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        SalesReturnDocumentPayload value,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE dbo.SalesReturns SET Status=N'Processed',ProcessedAt=@Now
            WHERE ReturnId=@ReturnId AND BusinessId=@BusinessId AND Status=N'Accepted';
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@ReturnId", value.ReturnId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@Now", timeProvider.GetUtcNow());
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DBConcurrencyException("The sales return could not be marked as processed.");
    }

}
