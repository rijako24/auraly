using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Application.Identity.Interfaces;
using Auraly.Platform.Domain.Repositories;
using Auraly.Contracts.Authorization;

namespace Auraly.Platform.Application.Identity.Services;

public class PermissionService : IPermissionService
{
    private readonly IUnitOfWork _unitOfWork;

    public PermissionService(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<IReadOnlyList<PermissionDto>> GetAllAsync(CancellationToken ct)
    {
        var permissions = await _unitOfWork.Permissions.GetAllAsync(ct);
        return permissions.Where(IsAssignable).Select(MapToDto).ToList();
    }

    public async Task<IReadOnlyList<PermissionDto>> GetByModuleAsync(string module, CancellationToken ct)
    {
        var permissions = await _unitOfWork.Permissions.GetByModuleAsync(module, ct);
        return permissions.Where(IsAssignable).Select(MapToDto).ToList();
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<PermissionDto>>> GetGroupedByModuleAsync(CancellationToken ct)
    {
        var permissions = await _unitOfWork.Permissions.GetAllAsync(ct);
        return permissions
            .Where(IsAssignable)
            .GroupBy(p => p.Module)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<PermissionDto>)g.Select(MapToDto).ToList());
    }

    internal static bool IsAssignable(Domain.Entities.Permission permission) =>
        permission.Resource != CommercePermissionCodes.OrdersReleaseRecovery;

    private static PermissionDto MapToDto(Domain.Entities.Permission p) => new(
        p.PermissionId, p.Module, p.Action, p.Resource, p.Description);
}
