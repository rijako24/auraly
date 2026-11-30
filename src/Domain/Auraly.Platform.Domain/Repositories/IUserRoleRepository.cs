using Auraly.Platform.Domain.Entities;

namespace Auraly.Platform.Domain.Repositories;

public interface IUserRoleRepository
{
    Task<IReadOnlyList<UserRole>> GetActiveGrantsAsync(Guid userId, CancellationToken ct);
    Task AddAsync(UserRole userRole, CancellationToken ct = default);
    void Delete(UserRole userRole);
}
