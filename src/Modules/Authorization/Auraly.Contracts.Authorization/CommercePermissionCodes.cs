namespace Auraly.Contracts.Authorization;

public static class CommercePermissionCodes
{
    public const string CatalogRead = "catalog.read";
    public const string CatalogWrite = "catalog.write";
    public const string EnrolledDevicesEnroll = "pos.devices.enroll";
    public const string OrdersRead = "orders.read";
    public const string OrdersReleaseRecovery = "orders.recovery.release";
    public const string SalesCreate = "sales.create";
    public const string SalesSelectPriceChannel = "sales.price_channels.select";
    public const string SalesChangePrice = "sales.change-price";
    public const string SalesReadCostAndMargin = "sales.lines.cost-margin.read";
    public const string SalesChangeDescription = "sales.lines.change-description";
    public const string SalesProratedDiscount = "sales.lines.prorated-discount";
    public const string SalesBelowCost = "sales.below-cost";
    public const string SalesReprint = "sales.reprint";
    public const string SalesCorrectPaymentMethods = "sales.payments.correct";
    public const string SalesRemoveLine = "sales.lines.remove";
    public const string SalesRestartDraft = "sales.drafts.restart";
    public const string SalesDeletePausedDraft = "sales.drafts.paused.delete";
    public const string PosApprovalsAuthorize = "pos.approvals.authorize";
    public const string PosApprovalsRead = "pos.approvals.read";
    public const string PosApprovalsManageCredential = "pos.approvals.manage_credential";
    public const string PosWorkspaceChange = "pos.workspace.change";
    public const string SalesReturn = "sales.return";
    public const string CashCount = "cash.count";
    public const string CashRead = "cash.read";
    public const string CashOpen = "cash.open";
    public const string CashHandoffApprove = "cash.handoff.approve";
    public const string CashClose = "cash.close";
}
