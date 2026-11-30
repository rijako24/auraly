using Microsoft.EntityFrameworkCore;
using Auraly.Platform.Domain.Entities;
using Auraly.Platform.Domain.Repositories;
using Auraly.Platform.Infrastructure.Data;

namespace Auraly.Platform.Infrastructure.Repositories;

public class UserRoleRepository : IUserRoleRepository
{
    private readonly ApplicationDbContext _context;

    public UserRoleRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<UserRole>> GetActiveGrantsAsync(Guid userId, CancellationToken ct) =>
        await _context.UserRoles.AsNoTracking()
            .Include(grant => grant.Role).ThenInclude(role => role.RolePermissions).ThenInclude(link => link.Permission)
            .Where(grant => grant.UserId == userId && grant.Role.IsActive &&
                (grant.BusinessId == null || grant.Business!.IsActive))
            .ToListAsync(ct);

    public async Task AddAsync(UserRole userRole, CancellationToken ct = default)
    {
        await _context.UserRoles.AddAsync(userRole, ct);
    }

    public void Delete(UserRole userRole)
    {
        _context.UserRoles.Remove(userRole);
    }

}
