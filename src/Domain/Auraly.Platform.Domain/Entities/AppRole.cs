namespace Auraly.Platform.Domain.Entities;

public class AppRole
{
    public const string AdministratorCode = "ADMINISTRATOR";
    public const string AdministrativeCode = "ADMINISTRATIVE";

    public Guid RoleId { get; set; }
    public Guid? TenantId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsSystemRole { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public virtual Tenant? Tenant { get; set; }
    public virtual ICollection<UserRole> UserRoles { get; set; } = new List<UserRole>();
    public virtual ICollection<RolePermission> RolePermissions { get; set; } = new List<RolePermission>();

    public bool IsOrderRecoveryReleaseRole =>
        (IsSystemRole && NormalizedName == AdministratorCode) ||
        NormalizedName == AdministrativeCode;
}
