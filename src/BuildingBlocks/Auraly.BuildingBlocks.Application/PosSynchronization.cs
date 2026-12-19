namespace Auraly.BuildingBlocks.Application.Synchronization;

public static class PosSynchronizationStreams
{
    public const string Catalog = "Catalog";
    public const string Customers = "Customers";
    public const string Sellers = "Sellers";
    public const string Security = "Security";
    public const string FiscalStatus = "FiscalStatus";
    public const string FiscalProvisioning = "FiscalProvisioning";
    public const string Approvals = "Approvals";
    public const string LocalOutbox = "LocalOutbox";
    public const string Authentication = "Authentication";
    public const string Configuration = "Configuration";
    public const string DeviceEnrollment = "DeviceEnrollment";
    public const string RestaurantCommands = "RestaurantCommands";
    public const string RestaurantCommandPrint = "RestaurantCommandPrint";
    public const string OrderClaims = "OrderClaims";
    public const string ManualVouchers = "ManualVouchers";
    public const string GoodsReceipts = "GoodsReceipts";
}

public static class PosSynchronizationGroups
{
    public static string Business(Guid tenantId, Guid businessId) =>
        $"tenant:{tenantId:D}:business:{businessId:D}";

    public static string Device(Guid tenantId, Guid deviceId) =>
        $"tenant:{tenantId:D}:device:{deviceId:D}";

    public static string User(Guid tenantId, Guid userId) =>
        $"tenant:{tenantId:D}:user:{userId:D}";

    public static string RestaurantCommands(Guid tenantId, Guid businessId) =>
        $"tenant:{tenantId:D}:business:{businessId:D}:restaurant-commands";

    public static string Target(PosSynchronizationInvalidation notice) =>
        notice.TargetDeviceId is { } deviceId
            ? Device(notice.TenantId, deviceId)
            : notice.Stream == PosSynchronizationStreams.RestaurantCommands
                ? RestaurantCommands(notice.TenantId, notice.BusinessId)
                : Business(notice.TenantId, notice.BusinessId);
}

public sealed record PosSynchronizationInvalidation(
    Guid NotificationId,
    Guid TenantId,
    Guid BusinessId,
    string Stream,
    long AvailableThroughCursor,
    DateTimeOffset OccurredAt,
    Guid? TargetDeviceId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? OrderClaimId = null);

public interface IPosSynchronizationPushGateway
{
    Task<Uri> CreateClientAccessUriAsync(
        Guid tenantId,
        Guid businessId,
        Guid deviceId,
        CancellationToken cancellationToken = default);

    Task<Uri> CreateUserClientAccessUriAsync(
        Guid tenantId,
        Guid businessId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task<Uri> CreateRestaurantCommandsClientAccessUriAsync(
        Guid tenantId,
        Guid businessId,
        Guid userId,
        CancellationToken cancellationToken = default);

    Task SendAsync(
        PosSynchronizationInvalidation invalidation,
        CancellationToken cancellationToken = default);
}

public interface IPosSynchronizationOutboxDispatcher
{
    Task DispatchPendingAsync(
        Guid tenantId,
        Guid businessId,
        CancellationToken cancellationToken = default);

    Task DispatchTenantPendingAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default);
}
