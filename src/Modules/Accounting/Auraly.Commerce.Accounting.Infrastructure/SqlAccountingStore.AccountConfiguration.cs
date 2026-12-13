using System.Data;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Commerce.Accounting.Domain;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

public sealed partial class SqlAccountingStore
{
    // Numeric prefixes are at most 31 exact seeks on the tenant/code unique index.
    private const string NearestPrefixAccount = """
        SELECT TOP(1) candidate.AccountId FROM OPENJSON(@Prefixes) WITH(Code nvarchar(32) '$') prefix
        JOIN dbo.AccountingAccounts candidate ON candidate.TenantId=@TenantId AND candidate.Code=prefix.Code
        ORDER BY LEN(candidate.Code) DESC
        """;

    private static void AddPrefixParameter(SqlCommand command, string code)
    {
        var lengths = Enumerable.Range(1, code.Length - 1).Where(length => code.Length <= 6 || length >= 6);
        command.Parameters.Add("@Prefixes", SqlDbType.NVarChar, -1).Value =
            System.Text.Json.JsonSerializer.Serialize(lengths.Select(length => code[..length]));
    }

    private static readonly string PreparePrefixParent = $"""
            IF EXISTS(SELECT 1 FROM dbo.AccountingAccounts WITH(UPDLOCK,HOLDLOCK)
                WHERE TenantId=@TenantId AND Code LIKE @ChildCode+N'_%' AND Code<>@ChildCode)
              THROW 51411,N'Ya existen cuentas con ese prefijo. Revisa su jerarquía antes de insertar un nivel intermedio.',1;
            DECLARE @Nearest uniqueidentifier=({NearestPrefixAccount});
            IF @Nearest<>@Parent OR (@Nearest IS NULL AND @Parent IS NOT NULL) OR (@Nearest IS NOT NULL AND @Parent IS NULL)
              THROW 51411,N'La cuenta padre cambió. Revisa el código antes de crear la cuenta.',1;
            IF EXISTS(SELECT 1 FROM dbo.AccountingAccounts WITH(UPDLOCK,HOLDLOCK)
                WHERE TenantId=@TenantId AND AccountId=@Nearest AND AllowsPosting=1)
            BEGIN
                IF EXISTS(SELECT 1 FROM dbo.AccountingAccounts WHERE TenantId=@TenantId AND AccountId=@Nearest
                    AND (IsActive=0 OR ConfigurationLockedAt IS NOT NULL OR FinancialFunction IS NULL OR FinancialFunction<>N'General'
                         OR RequiresParty=1 OR BankAccountId IS NOT NULL OR PaymentMethodOptionId IS NOT NULL))
                  OR EXISTS(SELECT 1 FROM [dbo].[AccountingAccounts] WHERE [ParentAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[BusinessReasons] WHERE [CounterpartAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[AccountingOpeningBalanceLines] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[AccountingAccountMappings] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[AccountingEntryLines] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [accounting].[VoucherDrafts] WHERE [CounterpartAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [accounting].[VoucherDraftLines] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [accounting].[BankAccounts] WHERE [AccountingAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [accounting].[BankAccounts] WHERE [HistoricalAccountingAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [compliance].[ComplianceConceptMappings] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[DocumentWithholdingLines] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[ExpenseConcepts] WHERE [ExpenseAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM reference.FinancialConcepts WHERE AccountId=@Nearest)
                  OR EXISTS(SELECT 1 FROM [sales].[InvoiceChargeVersions] WHERE [ExpenseAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[SupplierPaymentTenders] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [reference].[PaymentMethods] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [payroll].[PaymentBatches] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM payroll.ProfileAccountMappings WHERE DebitAccountId=@Nearest)
                  OR EXISTS(SELECT 1 FROM payroll.ProfileAccountMappings WHERE CreditAccountId=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[CustomerPaymentTenders] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[SalesDocuments] WHERE [CreditAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[SalesPayments] WHERE [AccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[SalesReturnCharges] WHERE [ExpenseAccountId]=@Nearest)
                  OR EXISTS(SELECT 1 FROM [dbo].[WithholdingRules] WHERE [DefaultAccountId]=@Nearest)
                  THROW 51411,N'El prefijo corresponde a un auxiliar configurado o utilizado. Conserva sus movimientos y elige otro código.',1;
                UPDATE dbo.AccountingAccounts SET AllowsPosting=0 WHERE TenantId=@TenantId AND AccountId=@Nearest;
            END;
            """;

    private const string EligibleAccountParent = """
        IsActive=1 AND AllowsPosting=0 AND (AccountType=@ChildType OR
          @ChildType=N'Cost' AND AccountType=N'Expense' AND LEFT(Code,1) IN(N'6',N'7'))
        AND LEN(Code)<LEN(@ChildCode) AND LEFT(@ChildCode,LEN(Code))=Code
        AND (LEN(@ChildCode)<=6 OR LEN(Code)>=6)
        """;

    private static async Task<AccountingAccountView?> ReadAccountForEditAsync(SqlConnection connection,
        SqlTransaction transaction, Guid tenantId, Guid accountId, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            SELECT AccountId,Code,Name,AccountType,AllowsPosting,RequiresParty,IsActive,RowVersion,
              ParentAccountId,FinancialFunction,BalanceSide,CAST(NULL AS uniqueidentifier) BusinessId,BankAccountId,PaymentMethodOptionId,ConfigurationLockedAt
            FROM dbo.AccountingAccounts WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@TenantId AND AccountId=@AccountId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@AccountId", accountId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAccount(reader) : null;
    }

    private async Task ValidateAccountConfigurationAsync(SqlConnection connection, SqlTransaction transaction,
        Guid tenantId, Guid accountId, string code, string type, bool allowsPosting, bool requiresParty,
        AccountingAccountSemantics? semantics, CancellationToken ct, bool preserveLegacyParent = false, bool resolveParentByCode = false)
    {
        if (semantics is null) return; // Existing clients retain their historical unclassified accounts.
        await using var command = new SqlCommand($"""
            {(resolveParentByCode ? PreparePrefixParent : "")}
            IF @Parent IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.AccountingAccounts WITH(UPDLOCK,HOLDLOCK)
              WHERE TenantId=@TenantId AND AccountId=@Parent AND AccountId<>@AccountId AND {EligibleAccountParent})
              THROW 51411,N'Selecciona una agrupación activa compatible cuyo código sea el inicio del código de esta cuenta.',1;
            IF LEN(@ChildCode)>6 AND @Parent IS NULL AND @PreserveLegacyParent=0
              THROW 51411,N'Selecciona la cuenta padre del auxiliar.',1;
            IF NOT EXISTS(SELECT 1 FROM reference.Options WITH(HOLDLOCK)
              WHERE CatalogCode=N'accounting-financial-function' AND Code=@Function AND IsActive=1)
              THROW 51411,N'La función financiera no está activa.',1;
            IF @BankId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM accounting.BankAccounts WITH(HOLDLOCK)
              WHERE TenantId=@TenantId AND BankAccountId=@BankId AND IsActive=1)
              THROW 51411,N'La cuenta bancaria no está activa o no pertenece a esta empresa.',1;
            IF @PaymentId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM reference.Options WITH(HOLDLOCK)
              WHERE OptionId=@PaymentId AND CatalogCode=N'payment-method' AND IsActive=1)
              THROW 51411,N'El medio de pago no está activo.',1;
            SELECT Code FROM reference.Options WITH(HOLDLOCK) WHERE OptionId=@PaymentId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@AccountId", accountId);
        command.Parameters.AddWithValue("@ChildCode", code);
        command.Parameters.AddWithValue("@ChildType", type);
        command.Parameters.AddWithValue("@PreserveLegacyParent", preserveLegacyParent);
        if (resolveParentByCode) AddPrefixParameter(command, code);
        AddAccountConfigurationParameters(command, semantics);
        var payment = await command.ExecuteScalarAsync(ct) as string;
        var error = PucAuxiliaryDefinition.Validate(semantics.FinancialFunction, type, semantics.BalanceSide,
            allowsPosting, requiresParty, semantics.BankAccountId.HasValue, payment);
        if (error is not null) throw new AccountingValidationException(error);
    }

    private static void AddAccountConfigurationParameters(SqlCommand command, AccountingAccountSemantics? value)
    {
        command.Parameters.Add("@Parent", SqlDbType.UniqueIdentifier).Value = (object?)value?.ParentAccountId ?? DBNull.Value;
        command.Parameters.Add("@Function", SqlDbType.NVarChar, 64).Value = (object?)value?.FinancialFunction ?? DBNull.Value;
        command.Parameters.Add("@Balance", SqlDbType.NVarChar, 6).Value = (object?)value?.BalanceSide ?? DBNull.Value;
        command.Parameters.Add("@BankId", SqlDbType.UniqueIdentifier).Value = (object?)value?.BankAccountId ?? DBNull.Value;
        command.Parameters.Add("@PaymentId", SqlDbType.UniqueIdentifier).Value = (object?)value?.PaymentMethodOptionId ?? DBNull.Value;
    }
}
