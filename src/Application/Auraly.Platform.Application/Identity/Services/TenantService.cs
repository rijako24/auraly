using System.Security.Cryptography;
using System.Text;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Platform.Application.Common.DTOs;
using Auraly.Platform.Application.Common.Exceptions;
using Auraly.Contracts.Tenants;
using Auraly.Contracts.TenantBilling;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Application.Identity.Interfaces;
using Auraly.Platform.Application.Services;
using Auraly.Platform.Domain.Entities;
using Auraly.Platform.Domain.Repositories;

namespace Auraly.Platform.Application.Identity.Services;

public sealed class TenantService(
    IUnitOfWork unitOfWork,
    ITenantProvisioner provisioner,
    IBlobStorageService blobStorage,
    IMediaUrlResolver mediaUrlResolver,
    IPosPricingSynchronizationWriter pricingSynchronization,
    IPosSynchronizationOutboxDispatcher synchronization) : ITenantService
{
    public async Task<TenantDto> GetByIdAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await unitOfWork.Tenants.GetByIdAsync(tenantId, ct)
            ?? throw new NotFoundException(nameof(Tenant), tenantId);
        var expiration = (await unitOfWork.Tenants.GetFiscalCertificateExpirationsAsync(null, ct, [tenantId]))
            .FirstOrDefault(value => value.TenantId == tenantId)?.ValidTo;
        return await MapToDtoWithBrandingAsync(tenant, expiration, ct);
    }

    public async Task<TenantBrandingDto> GetBrandingAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await unitOfWork.Tenants.GetByIdAsync(tenantId, ct)
            ?? throw new NotFoundException(nameof(Tenant), tenantId);
        return new(tenant.TenantId, tenant.Name, tenant.LegalName,
            await ResolveLogoUrlAsync(tenant, ct), tenant.Nit,
            tenant.VerificationDigit);
    }

    public async Task<TenantBrandingDto> GetPrintBrandingAsync(Guid tenantId, CancellationToken ct) =>
        (await GetConditionalPrintBrandingAsync(tenantId, null, ct)).Branding!;

    public async Task<TenantPrintBrandingResponseDto> GetConditionalPrintBrandingAsync(
        Guid tenantId, string? ifNoneMatch, CancellationToken ct)
    {
        var tenant = await unitOfWork.Tenants.GetPrintBrandingProfileAsync(tenantId, ct)
            ?? throw new NotFoundException(nameof(Tenant), tenantId);
        var identity = string.Join('\u001f', tenant.TenantId, tenant.PrimaryBusinessId,
            tenant.Name, tenant.LegalName, tenant.Nit, tenant.VerificationDigit,
            tenant.LogoMediaRef);
        var etag = $"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))}\"";
        if (string.Equals(ifNoneMatch, etag, StringComparison.Ordinal))
            return new(etag, null);
        string? logoSource = null;
        if (tenant.PrimaryBusinessId is { } businessId &&
            tenant.LogoMediaRef is { Length: > 0 } mediaRef)
        {
            if (Uri.TryCreate(mediaRef, UriKind.Absolute, out var legacyLogo) &&
                legacyLogo.Scheme == Uri.UriSchemeHttps)
            {
                // Old profiles may hold a SAS URL. Resolve its path against our
                // own business container instead of sending that URL to every print.
                var containerPath = $"/business-{businessId:N}/";
                if (legacyLogo.AbsolutePath.StartsWith(
                        containerPath, StringComparison.OrdinalIgnoreCase))
                    mediaRef = Uri.UnescapeDataString(
                        legacyLogo.AbsolutePath[containerPath.Length..]);
                else
                    return new(etag, new TenantBrandingDto(
                        tenant.TenantId, tenant.Name, tenant.LegalName,
                        null, tenant.Nit, tenant.VerificationDigit));
            }
            var contentType = Path.GetExtension(mediaRef).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => throw new InvalidOperationException("El formato del logo de la empresa no es válido.")
            };
            var bytes = await blobStorage.DownloadImageAsync(businessId, mediaRef, ct);
            logoSource = $"data:{contentType};base64,{Convert.ToBase64String(bytes)}";
        }
        return new(etag, new TenantBrandingDto(
            tenant.TenantId, tenant.Name, tenant.LegalName,
            logoSource, tenant.Nit, tenant.VerificationDigit));
    }

    public async Task<PagedResponse<TenantDto>> GetPagedAsync(PagedRequest request, CancellationToken ct)
    {
        var (items, totalCount) = await unitOfWork.Tenants.GetPagedAsync(request.Page, request.PageSize, request.Search, ct);
        var tenantIds = items.Select(item => item.Tenant.TenantId).ToArray();
        var expirations = (await unitOfWork.Tenants.GetFiscalCertificateExpirationsAsync(null, ct, tenantIds))
            .ToDictionary(value => value.TenantId, value => value.ValidTo);
        return new(items.Select(item => MapToDto(item.Tenant,
            expirations.GetValueOrDefault(item.Tenant.TenantId)) with
            {
                BusinessCount = item.BusinessCount,
                ActiveBusinessCount = item.ActiveBusinessCount,
                ActiveUserCount = item.ActiveUserCount
            }).ToList(),
            totalCount, request.Page, request.PageSize);
    }

    public async Task<IReadOnlyList<FiscalCertificateExpiryAlertDto>> GetFiscalCertificateExpiryAlertsAsync(
        Guid actorTenantId, CancellationToken ct = default)
    {
        var actorTenant = await unitOfWork.Tenants.GetByIdAsync(actorTenantId, ct)
            ?? throw new NotFoundException(nameof(Tenant), actorTenantId);
        if (!string.Equals(actorTenant.TenantKey, PlatformPermissions.PlatformTenantKey,
                StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenException("Las alertas de certificados DIAN pertenecen a la administración de plataforma Auraly.");
        var now = DateTimeOffset.UtcNow;
        var expirations = await unitOfWork.Tenants.GetFiscalCertificateExpirationsAsync(
            now.AddDays(30), ct);
        return expirations.Select(value => new FiscalCertificateExpiryAlertDto(
            value.TenantId, value.TenantName, value.ValidTo, value.ValidTo <= now)).ToList();
    }

    public Task<ProvisionTenantResult> ProvisionAsync(ProvisionTenantRequest request, Guid? actorUserId,
        TenantQuoteDto commercialQuote, CancellationToken ct)
        => provisioner.ProvisionAsync(request, actorUserId, commercialQuote, ct);

    public async Task<TenantDto> UpdateAsync(Guid tenantId, UpdateTenantRequest request, Guid actorUserId,
        CancellationToken ct = default)
    {
        var (name, email, maximumUsers, maximumEnrolledDevices, legalName, nit, verificationDigit,
            entityType, identificationTypeCode, inventoryCostBasis, allowPromotionChannelCombination, maximumBusinesses) = request;

        var (tenant, promotionPolicyChanged) = await unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            if (maximumUsers.HasValue || maximumEnrolledDevices.HasValue || maximumBusinesses.HasValue)
                _ = await unitOfWork.Tenants.GetByIdForCapacityUpdateAsync(tenantId, ct)
                    ?? throw new NotFoundException(nameof(Tenant), tenantId);
            var tenant = await unitOfWork.Tenants.GetByIdAsync(tenantId, ct)
                ?? throw new NotFoundException(nameof(Tenant), tenantId);
            if (name is not null)
            {
                if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("El nombre comercial es obligatorio.");
                tenant.Name = name.Trim();
            }
            if (email is not null)
            {
                if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
                    throw new ArgumentException("El correo empresarial no es válido.");
                tenant.Email = email.Trim();
            }
            tenant.UpdatedAt = DateTime.UtcNow;
            if (maximumUsers is < 1) throw new ArgumentException("El l\u00edmite de usuarios debe ser al menos 1.");
            if (maximumEnrolledDevices is < 0) throw new ArgumentException("El l\u00edmite de cajas no puede ser negativo.");
            if (maximumUsers < tenant.ActiveUserCount)
                throw new ConflictException($"El cupo no puede ser menor que los {tenant.ActiveUserCount} usuarios activos actuales.");
            if (maximumEnrolledDevices < tenant.ActiveEnrolledDeviceCount)
                throw new ConflictException($"El cupo no puede ser menor que las {tenant.ActiveEnrolledDeviceCount} cajas enroladas actuales.");
            if (maximumBusinesses is < 1)
                throw new DomainValidationException(nameof(request.MaximumBusinesses), "El límite de sedes debe ser al menos 1.");
            if (maximumBusinesses < tenant.ActiveBusinessCount)
                throw new ConflictException($"El cupo no puede ser menor que las {tenant.ActiveBusinessCount} sedes activas actuales.");
            if (maximumBusinesses is { } siteLimit && siteLimit != tenant.MaximumBusinesses)
            {
                await unitOfWork.AuditLogs.AddAsync(new AuditLog
                {
                    AuditLogId = Guid.NewGuid(),
                    UserId = actorUserId,
                    TenantId = tenantId,
                    Action = "Tenant.BusinessCapacityUpdated",
                    EntityType = nameof(Tenant),
                    EntityId = tenantId.ToString("D"),
                    OldValues = System.Text.Json.JsonSerializer.Serialize(new { maximumBusinesses = tenant.MaximumBusinesses }),
                    NewValues = System.Text.Json.JsonSerializer.Serialize(new { maximumBusinesses = siteLimit }),
                    Timestamp = tenant.UpdatedAt.Value
                }, ct);
                tenant.MaximumBusinesses = siteLimit;
            }
            if (maximumUsers.HasValue) tenant.MaximumUsers = maximumUsers.Value;
            if (maximumEnrolledDevices.HasValue) tenant.MaximumEnrolledDevices = maximumEnrolledDevices.Value;
            if (inventoryCostBasis is not null)
            {
                if (inventoryCostBasis is not ("LatestReceiptCost" or "WeightedAverageCost"))
                    throw new ArgumentException("La base de costo de inventario no es válida.");
                tenant.InventoryCostBasis = inventoryCostBasis;
            }
            var promotionPolicyChanged = allowPromotionChannelCombination.HasValue
                && tenant.AllowPromotionChannelCombination != allowPromotionChannelCombination.Value;
            if (allowPromotionChannelCombination.HasValue)
                tenant.AllowPromotionChannelCombination = allowPromotionChannelCombination.Value;
            var changesLegalIdentity = legalName is not null || nit is not null || verificationDigit is not null
                || entityType is not null || identificationTypeCode is not null;
            if (changesLegalIdentity)
            {
                var nextLegalName = legalName?.Trim() ?? tenant.LegalName;
                var nextNit = nit?.Trim() ?? tenant.Nit;
                var nextEntityType = entityType?.Trim() ?? tenant.EntityType ?? "Organization";
                var nextIdentificationType = identificationTypeCode?.Trim() ?? tenant.IdentificationTypeCode ?? "NIT";
                if (!await unitOfWork.Tenants.IsReferenceOptionActiveAsync("tenant-entity-type", nextEntityType, ct)
                    || !await unitOfWork.Tenants.IsReferenceOptionActiveAsync("tenant-identification-type", nextIdentificationType, ct))
                    throw new ArgumentException("Selecciona un tipo de persona y de identificación vigentes.");
                if (nextEntityType == "NaturalPerson" && nextIdentificationType == "NIT"
                    || nextEntityType == "Organization" && nextIdentificationType != "NIT")
                    throw new ArgumentException("La persona natural usa un documento personal y la persona jurídica usa NIT.");
                var nextVerificationDigit = nextIdentificationType == "NIT"
                    ? verificationDigit?.Trim() ?? tenant.VerificationDigit
                    : null;
                if (string.IsNullOrWhiteSpace(nextLegalName) || string.IsNullOrWhiteSpace(nextNit)
                    || nextIdentificationType == "NIT" && string.IsNullOrWhiteSpace(nextVerificationDigit))
                    throw new ArgumentException("Completa la identidad legal y el documento del tenant.");
                TenantProvisioningRequestValidator.ValidateIdentification(
                    nextIdentificationType, nextNit!, nextVerificationDigit);
                if (!await unitOfWork.Tenants.UpdateLegalIdentityAsync(tenantId, nextLegalName, nextNit,
                        nextVerificationDigit, nextEntityType, nextIdentificationType, DateTimeOffset.UtcNow, ct))
                    throw new ConflictException("El tenant no tiene un perfil legal editable.");
                tenant.LegalName = nextLegalName;
                tenant.Nit = nextNit;
                tenant.VerificationDigit = nextVerificationDigit;
                tenant.EntityType = nextEntityType;
                tenant.IdentificationTypeCode = nextIdentificationType;
            }
            await unitOfWork.SaveChangesAsync(ct);
            return (tenant, promotionPolicyChanged);
        }, ct);
        if (promotionPolicyChanged)
        {
            var businessIds = (await unitOfWork.Businesses.GetByTenantIdAsync(tenantId, ct))
                .Where(business => business.IsActive)
                .Select(business => business.BusinessId)
                .ToArray();
            await pricingSynchronization.EnqueueBusinessesAsync(businessIds, ct);
            foreach (var businessId in businessIds)
                await synchronization.DispatchPendingAsync(
                    tenantId, businessId, CancellationToken.None);
        }
        var expiration = (await unitOfWork.Tenants.GetFiscalCertificateExpirationsAsync(null, ct, [tenantId]))
            .FirstOrDefault(value => value.TenantId == tenantId)?.ValidTo;
        return await MapToDtoWithBrandingAsync(tenant, expiration, ct);
    }

    public async Task<TenantDto> UploadLogoAsync(Guid tenantId, Stream stream, string fileName,
        CancellationToken ct = default)
    {
        var tenant = await unitOfWork.Tenants.GetByIdAsync(tenantId, ct)
            ?? throw new NotFoundException(nameof(Tenant), tenantId);
        if (tenant.PrimaryBusinessId is not { } businessId)
            throw new ConflictException("El tenant no tiene una sede principal para almacenar su logo.");
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp"))
            throw new ArgumentException("Usa un logo JPG, PNG o WEBP.");
        var mediaRef = await blobStorage.UploadImageAsync(
            businessId, stream, $"tenant-branding/{Guid.NewGuid():N}{extension}");
        var affectedBusinessIds = await unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            if (!await unitOfWork.Tenants.UpdateLogoAsync(
                    tenantId, mediaRef, DateTimeOffset.UtcNow, ct))
                throw new ConflictException("El tenant no tiene un perfil legal editable.");
            var businessIds = (await unitOfWork.Businesses.GetByTenantIdAsync(tenantId, ct))
                .Where(business => business.IsActive)
                .Select(business => business.BusinessId)
                .ToArray();
            await pricingSynchronization.EnqueueBusinessesAsync(businessIds, ct);
            return businessIds;
        }, ct);
        tenant.LogoMediaRef = mediaRef;
        foreach (var affectedBusinessId in affectedBusinessIds)
            await synchronization.DispatchPendingAsync(
                tenantId, affectedBusinessId, CancellationToken.None);
        var expiration = (await unitOfWork.Tenants.GetFiscalCertificateExpirationsAsync(null, ct, [tenantId]))
            .FirstOrDefault(value => value.TenantId == tenantId)?.ValidTo;
        return await MapToDtoWithBrandingAsync(tenant, expiration, ct);
    }

    public async Task DeactivateAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await unitOfWork.Tenants.GetByIdAsync(tenantId, ct)
            ?? throw new NotFoundException(nameof(Tenant), tenantId);
        tenant.IsActive = false;
        tenant.UpdatedAt = DateTime.UtcNow;
        await unitOfWork.SaveChangesAsync(ct);
        await unitOfWork.Tenants.RevokeActiveAuthenticationSessionsAsync(tenantId, DateTimeOffset.UtcNow, ct);
    }

    public async Task ActivateAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await unitOfWork.Tenants.GetByIdAsync(tenantId, ct)
            ?? throw new NotFoundException(nameof(Tenant), tenantId);
        tenant.IsActive = true;
        tenant.UpdatedAt = DateTime.UtcNow;
        await unitOfWork.SaveChangesAsync(ct);

    }
    private static TenantDto MapToDto(Tenant tenant, DateTimeOffset? fiscalCertificateValidTo = null) => new(
        tenant.TenantId, tenant.TenantKey, tenant.Name, tenant.Email, tenant.IsActive,
        tenant.CreatedAt, tenant.Businesses?.Count ?? 0,
        tenant.MaximumUsers, tenant.MaximumEnrolledDevices, tenant.InventoryCostBasis,
        tenant.AllowPromotionChannelCombination,
        tenant.ActiveUserCount, tenant.ActiveEnrolledDeviceCount,
        tenant.LegalName, tenant.Nit, tenant.VerificationDigit,
        tenant.EntityType, tenant.IdentificationTypeCode, null, fiscalCertificateValidTo,
        tenant.MaximumBusinesses, tenant.ActiveBusinessCount);

    private async Task<TenantDto> MapToDtoWithBrandingAsync(
        Tenant tenant, DateTimeOffset? fiscalCertificateValidTo, CancellationToken ct)
    {
        var value = MapToDto(tenant, fiscalCertificateValidTo);
        return value with { LogoUrl = await ResolveLogoUrlAsync(tenant, ct) };
    }

    private async Task<string?> ResolveLogoUrlAsync(Tenant tenant, CancellationToken ct)
    {
        if (tenant.PrimaryBusinessId is not { } businessId
            || string.IsNullOrWhiteSpace(tenant.LogoMediaRef))
            return null;
        return await mediaUrlResolver.ResolveAsync(businessId, tenant.LogoMediaRef, ct);
    }
}
