namespace Auraly.Platform.Application.Identity.DTOs;

public sealed record UserAccessRoleOption(
    Guid RoleId, string Name, string? Description, bool IsActive, bool IsPlatform,
    IReadOnlyList<Guid> CreateAt, IReadOnlyList<Guid> AssignAt, IReadOnlyList<Guid> RemoveAt,
    bool CanRemoveTenantWide);
