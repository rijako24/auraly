namespace Auraly.Platform.Application.Identity.DTOs;

public record AssignRoleRequest(Guid RoleId, Guid? BusinessId = null);

public sealed record UpdateUserRoleAssignmentsRequest(
    IReadOnlyCollection<AssignRoleRequest> Add, IReadOnlyCollection<AssignRoleRequest> Remove);
