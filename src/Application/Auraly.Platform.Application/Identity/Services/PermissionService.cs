using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Application.Identity.Interfaces;
using Auraly.Platform.Domain.Repositories;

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
        return permissions.Select(MapToDto).ToList();
    }

    public async Task<IReadOnlyList<PermissionDto>> GetByModuleAsync(string module, CancellationToken ct)
    {
        var permissions = await _unitOfWork.Permissions.GetByModuleAsync(module, ct);
        return permissions.Select(MapToDto).ToList();
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<PermissionDto>>> GetGroupedByModuleAsync(CancellationToken ct)
    {
        var permissions = await _unitOfWork.Permissions.GetAllAsync(ct);
        return permissions
            .GroupBy(p => p.Module)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<PermissionDto>)g.Select(MapToDto).ToList());
    }

    private static PermissionDto MapToDto(Domain.Entities.Permission p) => new(
        p.PermissionId, p.Module, p.Action, p.Resource, p.Description);
}
