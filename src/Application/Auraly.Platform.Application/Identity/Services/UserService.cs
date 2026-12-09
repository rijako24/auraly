using Auraly.Contracts.Authorization;
using Auraly.BuildingBlocks.Application.Synchronization;
using Microsoft.Extensions.Logging;
using Auraly.Platform.Application.Auth.Interfaces;
using Auraly.Platform.Application.Common.DTOs;
using Auraly.Platform.Application.Common.Exceptions;
using Auraly.Platform.Application.Common.Interfaces;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Application.Identity.Interfaces;
using Auraly.Platform.Domain.Entities;
using Auraly.Platform.Domain.Repositories;

namespace Auraly.Platform.Application.Identity.Services;

public class UserService : IUserService
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly ILogger<UserService> _logger;
    private readonly IPosSecuritySynchronizationWriter _securitySynchronization;
    private readonly IPosSynchronizationOutboxDispatcher _synchronization;

    public UserService(
        IUnitOfWork unitOfWork,
        IPasswordHasher passwordHasher,
        ICorrelationIdProvider correlationIdProvider,
        ILogger<UserService> logger,
        IPosSecuritySynchronizationWriter securitySynchronization,
        IPosSynchronizationOutboxDispatcher synchronization)
    {
        _unitOfWork = unitOfWork;
        _passwordHasher = passwordHasher;
        _correlationIdProvider = correlationIdProvider;
        _logger = logger;
        _securitySynchronization = securitySynchronization;
        _synchronization = synchronization;
    }

    public async Task<UserDto> GetByIdAsync(Guid userId, CancellationToken ct)
    {
        var user = await _unitOfWork.AppUsers.GetWithRolesAndPermissionsAsync(userId, ct)
            ?? throw new NotFoundException(nameof(AppUser), userId);

        return MapToDto(user);
    }

    public async Task<PagedResponse<UserDto>> GetPagedAsync(Guid tenantId, PagedRequest request, CancellationToken ct)
    {
        var (items, totalCount) = await _unitOfWork.AppUsers.GetPagedByTenantAsync(
            tenantId, request.Page, request.PageSize, request.Search, ct);

        return new PagedResponse<UserDto>(
            items.Select(MapToDto).ToList(),
            totalCount, request.Page, request.PageSize);
    }

    public async Task<UserDto> CreateAsync(Guid tenantId, CreateUserRequest request, Guid createdByUserId, CancellationToken ct)
    {
        var result = await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            var normalizedUsername = request.Username.ToUpperInvariant();
            var normalizedEmail = request.Email.ToUpperInvariant();
            var requestedRoles = request.Roles ?? [];
            await EnsureTenantCanAddActiveUserAsync(tenantId, ct);

            if (await _unitOfWork.AppUsers.ExistsWithUsernameAsync(tenantId, normalizedUsername, ct: ct))
                throw new ConflictException($"El nombre de usuario '{request.Username}' ya está en uso.");
            if (await _unitOfWork.AppUsers.ExistsWithEmailAsync(tenantId, normalizedEmail, ct: ct))
                throw new ConflictException($"El email '{request.Email}' ya está registrado.");

            ValidateRoleAssignments(requestedRoles);
            await AuthorizeRoleChangesAsync(tenantId,
                requestedRoles.Select(item => (item, "users.create")).ToArray(), createdByUserId, ct);

            var offlinePassword = PosOfflinePasswordHasher.Hash(request.Password, DateTimeOffset.UtcNow);
            var user = new AppUser
            {
                UserId = Guid.NewGuid(),
                TenantId = tenantId,
                Username = request.Username,
                PartyId = request.PartyId,
                NormalizedUsername = normalizedUsername,
                Email = request.Email,
                NormalizedEmail = normalizedEmail,
                PasswordHash = _passwordHasher.Hash(request.Password),
                PosOfflinePasswordSalt = offlinePassword.Salt,
                PosOfflinePasswordHash = offlinePassword.Hash,
                PosOfflinePasswordIterations = offlinePassword.Iterations,
                PosOfflinePasswordChangedAt = offlinePassword.ChangedAt,
                FirstName = request.FirstName,
                LastName = request.LastName,
                PhoneNumber = request.PhoneNumber,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                CreatedByUserId = createdByUserId
            };

            await _unitOfWork.AppUsers.AddAsync(user, ct);
            foreach (var assignment in requestedRoles)
                await _unitOfWork.UserRoles.AddAsync(NewRoleAssignment(user.UserId, assignment, createdByUserId), ct);
            await _unitOfWork.SaveChangesAsync(ct);
            await _securitySynchronization.EnqueueUserAsync(tenantId, user.UserId, ct);
            _logger.LogInformation(
                "User {Username} created by {CreatedBy} [CorrelationId: {CorrelationId}]",
                user.Username, createdByUserId, _correlationIdProvider.CorrelationId);
            var created = await _unitOfWork.AppUsers.GetWithRolesAndPermissionsAsync(user.UserId, ct)
                ?? throw new NotFoundException(nameof(AppUser), user.UserId);
            return MapToDto(created);
        }, ct);
        await DispatchSecurityAsync(tenantId);
        return result;
    }

    public async Task<UserDto> UpdateAsync(Guid userId, UpdateUserRequest request, CancellationToken ct)
    {
        var result = await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            var user = await _unitOfWork.AppUsers.GetByIdAsync(userId, ct)
                ?? throw new NotFoundException(nameof(AppUser), userId);
            if (request.Username is not null)
            {
                var username = request.Username.Trim();
                if (username.Length is 0 or > 100)
                    throw new DomainValidationException("username", "El nombre de usuario debe tener entre 1 y 100 caracteres.");
                var normalizedUsername = username.ToUpperInvariant();
                if (await _unitOfWork.AppUsers.ExistsWithUsernameAsync(user.TenantId, normalizedUsername, userId, ct))
                    throw new ConflictException("El nombre de usuario ya está en uso.");
                user.Username = username;
                user.NormalizedUsername = normalizedUsername;
            }
            if (request.FirstName is not null) user.FirstName = request.FirstName;
            if (request.LastName is not null) user.LastName = request.LastName;
            if (request.PhoneNumber is not null) user.PhoneNumber = request.PhoneNumber;
            if (request.AvatarUrl is not null) user.AvatarUrl = request.AvatarUrl;
            user.UpdatedAt = DateTime.UtcNow;
            _unitOfWork.AppUsers.Update(user);
            await _unitOfWork.SaveChangesAsync(ct);
            await _securitySynchronization.EnqueueUserAsync(user.TenantId, user.UserId, ct);
            return (User: MapToDto(user), user.TenantId);
        }, ct);
        await DispatchSecurityAsync(result.TenantId);
        return result.User;
    }

    public async Task ResetPasswordAsync(Guid userId, ResetUserPasswordRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length < 10)
            throw new DomainValidationException("password", "La contraseña debe tener al menos 10 caracteres.");

        var tenantId = await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            var user = await _unitOfWork.AppUsers.GetByIdAsync(userId, ct)
                ?? throw new NotFoundException(nameof(AppUser), userId);
            var offlinePassword = PosOfflinePasswordHasher.Hash(request.Password, DateTimeOffset.UtcNow);
            user.PasswordHash = _passwordHasher.Hash(request.Password);
            user.PosOfflinePasswordSalt = offlinePassword.Salt;
            user.PosOfflinePasswordHash = offlinePassword.Hash;
            user.PosOfflinePasswordIterations = offlinePassword.Iterations;
            user.PosOfflinePasswordChangedAt = offlinePassword.ChangedAt;
            user.AccessFailedCount = 0;
            user.LockoutEnd = null;
            user.UpdatedAt = DateTime.UtcNow;
            _unitOfWork.AppUsers.Update(user);
            await _unitOfWork.RefreshTokens.RevokeAllByUserIdAsync(userId, ct);
            await _unitOfWork.SaveChangesAsync(ct);
            await _securitySynchronization.EnqueueUserAsync(user.TenantId, user.UserId, ct);
            return user.TenantId;
        }, ct);
        await DispatchSecurityAsync(tenantId);
    }
    public async Task DeactivateAsync(Guid userId, CancellationToken ct)
    {
        var tenantId = await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            var user = await _unitOfWork.AppUsers.GetByIdAsync(userId, ct)
                ?? throw new NotFoundException(nameof(AppUser), userId);
            user.IsActive = false;
            user.UpdatedAt = DateTime.UtcNow;
            _unitOfWork.AppUsers.Update(user);
            await _unitOfWork.RefreshTokens.RevokeAllByUserIdAsync(userId, ct);
            await _unitOfWork.SaveChangesAsync(ct);
            await _securitySynchronization.EnqueueUserAsync(user.TenantId, user.UserId, ct);
            return user.TenantId;
        }, ct);
        await DispatchSecurityAsync(tenantId);
    }

    public async Task ActivateAsync(Guid userId, CancellationToken ct)
    {
        var result = await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            var user = await _unitOfWork.AppUsers.GetByIdAsync(userId, ct)
                ?? throw new NotFoundException(nameof(AppUser), userId);
            if (user.IsActive) return (user.TenantId, Changed: false);

            await EnsureTenantCanAddActiveUserAsync(user.TenantId, ct);
            user.IsActive = true;
            user.AccessFailedCount = 0;
            user.LockoutEnd = null;
            user.UpdatedAt = DateTime.UtcNow;
            _unitOfWork.AppUsers.Update(user);
            await _unitOfWork.SaveChangesAsync(ct);
            await _securitySynchronization.EnqueueUserAsync(user.TenantId, user.UserId, ct);
            return (user.TenantId, Changed: true);
        }, ct);
        if (result.Changed) await DispatchSecurityAsync(result.TenantId);
    }

    public async Task AssignRoleAsync(Guid tenantId, Guid userId, AssignRoleRequest request,
        Guid actorUserId, CancellationToken ct) =>
        await ChangeRoleAssignmentsAsync(tenantId, userId, new([request], []), actorUserId, strict: true, ct);

    public async Task RemoveRoleAsync(Guid tenantId, Guid userId, Guid roleId, Guid? businessId,
        Guid actorUserId, CancellationToken ct) =>
        await ChangeRoleAssignmentsAsync(tenantId, userId, new([], [new(roleId, businessId)]), actorUserId, strict: true, ct);

    public Task<UserDto> UpdateRoleAssignmentsAsync(Guid tenantId, Guid userId,
        UpdateUserRoleAssignmentsRequest request, Guid actorUserId, CancellationToken ct) =>
        ChangeRoleAssignmentsAsync(tenantId, userId, request, actorUserId, strict: false, ct);

    private async Task<UserDto> ChangeRoleAssignmentsAsync(Guid tenantId, Guid userId,
        UpdateUserRoleAssignmentsRequest request, Guid actorUserId, bool strict, CancellationToken ct)
    {
        if (request.Add is null || request.Remove is null)
            throw new DomainValidationException(nameof(request), "Indica las asignaciones que quieres añadir y quitar.");
        ValidateRoleAssignments(request.Add.Concat(request.Remove).ToArray());
        var changes = request.Add.Select(item => (Assignment: item, Action: "users.assign_role"))
            .Concat(request.Remove.Select(item => (Assignment: item, Action: "users.remove_role"))).ToArray();

        var (result, changed) = await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            var user = await _unitOfWork.AppUsers.GetForRoleUpdateAsync(tenantId, userId, ct)
                ?? throw new NotFoundException(nameof(AppUser), userId);
            await AuthorizeRoleChangesAsync(tenantId, changes, actorUserId, ct);

            var current = user.UserRoles.ToDictionary(item => new AssignRoleRequest(item.RoleId, item.BusinessId));
            var additions = request.Add.Where(item => !current.ContainsKey(item)).ToArray();
            var removals = request.Remove.Where(current.ContainsKey).ToArray();
            if (strict && request.Add.Count != additions.Length)
                throw new ConflictException("El usuario ya tiene asignado este rol en el alcance indicado.");
            if (strict && request.Remove.Count != removals.Length)
            {
                var missing = request.Remove.Single();
                throw new NotFoundException("UserRole", $"{userId}/{missing.RoleId}/{missing.BusinessId}");
            }
            if (additions.Length == 0 && removals.Length == 0)
                return (MapToDto(user), false);

            foreach (var item in removals)
            {
                _unitOfWork.UserRoles.Delete(current[item]);
                user.UserRoles.Remove(current[item]);
            }
            foreach (var item in additions)
                await _unitOfWork.UserRoles.AddAsync(NewRoleAssignment(userId, item, actorUserId), ct);

            await _unitOfWork.SaveChangesAsync(ct);
            await _securitySynchronization.EnqueueUserAsync(tenantId, userId, ct);
            // Hydrate the new assignments with the same role and site labels as the user detail.
            var updated = await _unitOfWork.AppUsers.GetWithRolesAndPermissionsAsync(userId, ct)
                ?? throw new NotFoundException(nameof(AppUser), userId);
            return (MapToDto(updated), true);
        }, ct);

        if (changed) await DispatchSecurityAsync(tenantId);
        return result;
    }

    private static void ValidateRoleAssignments(IReadOnlyCollection<AssignRoleRequest> assignments)
    {
        if (assignments.Count > 500 || assignments.Any(item => item is null || item.RoleId == Guid.Empty || item.BusinessId == Guid.Empty))
            throw new DomainValidationException(nameof(assignments), "Las asignaciones contienen identificadores inválidos o demasiados cambios.");
        if (assignments.Distinct().Count() != assignments.Count)
            throw new ConflictException("No puedes indicar dos cambios para el mismo rol en el mismo alcance.");
    }

    private static UserRole NewRoleAssignment(Guid userId, AssignRoleRequest assignment, Guid actorUserId) => new()
    {
        UserRoleId = Guid.NewGuid(),
        UserId = userId,
        RoleId = assignment.RoleId,
        BusinessId = assignment.BusinessId,
        AssignedAt = DateTime.UtcNow,
        AssignedByUserId = actorUserId
    };

    private async Task AuthorizeRoleChangesAsync(Guid tenantId,
        IReadOnlyCollection<(AssignRoleRequest Assignment, string Action)> changes, Guid actorUserId, CancellationToken ct)
    {
        if (changes.Count == 0) return;
        var actor = await _unitOfWork.AppUsers.GetByIdAsync(actorUserId, ct)
            ?? throw new NotFoundException(nameof(AppUser), actorUserId);
        var grants = await _unitOfWork.UserRoles.GetActiveGrantsAsync(actorUserId, ct);
        var globalPermissions = Resources(grants.Where(grant => grant.BusinessId == null &&
            (grant.Role.TenantId == actor.TenantId || grant.Role.TenantId == null)));
        var isPlatform = string.Equals(actor.Tenant.TenantKey, PlatformPermissions.PlatformTenantKey,
            StringComparison.OrdinalIgnoreCase);
        var isPlatformAdministrator = isPlatform && globalPermissions.Contains(PlatformPermissions.TenantsRead);
        if (!actor.IsActive || (tenantId != actor.TenantId && !isPlatformAdministrator))
            throw new ForbiddenException("No puedes administrar roles en esta organización.");

        var businessIds = changes
            .Where(change => change.Action != "users.remove_role" && change.Assignment.BusinessId.HasValue)
            .Select(change => change.Assignment.BusinessId!.Value)
            .Distinct().ToArray();
        if (businessIds.Length > 0 &&
            await _unitOfWork.Businesses.CountActiveForTenantAsync(tenantId, businessIds, ct) != businessIds.Length)
            throw new ForbiddenException("Solo puedes asignar roles en sedes activas de esta organización.");

        var roleIds = changes.Select(change => change.Assignment.RoleId).Distinct().ToArray();
        var roles = (await _unitOfWork.AppRoles.GetWithPermissionsAsync(roleIds, ct))
            .ToDictionary(role => role.RoleId);
        var permissionsBySite = grants.Where(grant => grant.BusinessId.HasValue && grant.Role.TenantId == tenantId)
            .GroupBy(grant => grant.BusinessId!.Value).ToDictionary(group => group.Key, Resources);
        foreach (var (assignment, action) in changes)
        {
            if (!roles.TryGetValue(assignment.RoleId, out var role))
                throw new NotFoundException(nameof(AppRole), assignment.RoleId);
            if (role.TenantId != tenantId)
                throw new ForbiddenException("El usuario y el rol deben pertenecer a la misma organización.");
            if (!role.IsActive && action != "users.remove_role")
                throw new ConflictException("El rol está inactivo.");

            var localPermissions = assignment.BusinessId is { } id ? permissionsBySite.GetValueOrDefault(id) : null;
            bool CanDelegate(string resource) =>
                globalPermissions.Contains(resource) || localPermissions?.Contains(resource) == true;
            if (!CanDelegate(action))
                throw new ForbiddenException("No tienes permiso para administrar roles en ese alcance.");
            var rolePermissions = role.RolePermissions.Select(item => item.Permission.Resource)
                .Where(resource => resource != CommercePermissionCodes.OrdersReleaseRecovery);
            if (!isPlatformAdministrator && rolePermissions.Any(resource => !CanDelegate(resource)))
                throw new ForbiddenException("El rol incluye permisos que no puedes delegar en esa sede.");
            if (!isPlatformAdministrator && action == "users.assign_role" && role.IsOrderRecoveryReleaseRole &&
                (!CanDelegate(CommercePermissionCodes.OrdersRead) ||
                 !grants.Any(grant => grant.Role.TenantId == tenantId && grant.Role.IsOrderRecoveryReleaseRole &&
                     (grant.BusinessId is null || grant.BusinessId == assignment.BusinessId))))
                throw new ForbiddenException("Solo un administrador o administrativo autorizado en ese alcance puede asignar ese rol.");
            if (rolePermissions.Any(PlatformPermissions.IsPlatformPermission) &&
                (!isPlatform || tenantId != actor.TenantId || !globalPermissions.Contains(PlatformPermissions.Assign)))
                throw new ForbiddenException("Los roles con permisos de plataforma solo se pueden delegar dentro de @auraly por un usuario autorizado.");
        }
    }

    private static HashSet<string> Resources(IEnumerable<UserRole> grants) =>
        grants.SelectMany(grant => grant.Role.RolePermissions.Select(item => item.Permission.Resource))
            .ToHashSet(StringComparer.Ordinal);

    public async Task<IReadOnlyList<string>> GetUserPermissionsAsync(Guid userId, Guid? businessId, CancellationToken ct)
    {
        return await _unitOfWork.Permissions.GetResourcesByUserIdAsync(userId, businessId, ct);
    }

    private async Task EnsureTenantCanAddActiveUserAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await _unitOfWork.Tenants.GetByIdForCapacityUpdateAsync(tenantId, ct)
            ?? throw new NotFoundException(nameof(Tenant), tenantId);
        if (!tenant.IsActive)
            throw new ConflictException("La organizaci\u00f3n est\u00e1 inactiva. Act\u00edvala antes de crear o reactivar usuarios.");

        var activeUsers = await _unitOfWork.AppUsers.CountActiveByTenantAsync(tenantId, ct);
        if (activeUsers >= tenant.MaximumUsers)
            throw new ConflictException($"La organizaci\u00f3n alcanz\u00f3 su capacidad de {tenant.MaximumUsers} usuarios activos. Inactiva un usuario o solicita a un administrador de Auraly ampliar el cupo.");
    }

    private Task DispatchSecurityAsync(Guid tenantId) =>
        _synchronization.DispatchTenantPendingAsync(tenantId, CancellationToken.None);

    private static UserDto MapToDto(AppUser user) => new(
        user.UserId, user.TenantId, user.PartyId, user.Username, user.Email,
        user.FirstName, user.LastName, user.PhoneNumber, user.AvatarUrl,
        user.IsActive, user.EmailConfirmed, user.LastLoginAt, user.CreatedAt,
        user.UserRoles.Select(ur => new UserRoleDto(
            ur.RoleId, ur.Role.Name, ur.BusinessId,
            ur.Business?.Name, ur.AssignedAt)).ToList());
}
