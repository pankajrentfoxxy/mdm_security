using Rdc.Contracts;

namespace Rdc.Platform.Security;

public enum Permission
{
    SelfRead,
    FleetRead,
    DeviceRead,
    DeviceRegister,
    EnrollmentTokenCreate,
    QcSignOff,
    LifecycleManage,
    DecommissionRequest,
    DecommissionVerify,
    CommandRead,
    CommandRequestRoutine,
    CommandRequestSensitive,
    CommandApprove,
    PolicyRead,
    PolicyDraft,
    PolicyPublish,
    TemplateDraft,
    TemplatePublish,
    CustomerFlagsManage,
    ContractRead,
    RecoveryRead,
    RecoveryWrite,
    SecurityEventRead,
    SecurityEventManage,
    AuditRead,
    AuditExport,
    ErpSyncRead,
    ErpSyncManage,
    UsersRead,
    RolesManage,
    SystemConfig,
    /// <summary>Tenant admin: approve a platform support grant into this tenant.</summary>
    SupportGrantApprove,
    /// <summary>M3 (ADR-0022): request vendor_lock / vendor_unlock and set a check-in deadline. Approval is still CommandApprove.</summary>
    VendorLockRequest,
    /// <summary>M3: issue a permanent or temporary unlock code for a lock (step-up, reason, audited).</summary>
    UnlockCodeIssue,
    /// <summary>M3: issue a per-device technician recovery code that ends any restriction (step-up, reason, audited).</summary>
    RecoveryCodeIssue,
    /// <summary>M3: read and store escrowed BitLocker recovery keys and BIOS supervisor passwords (reveal needs step-up).</summary>
    SecretEscrowRead,
    /// <summary>ADR-0025: see where a device in Lost mode was. Security roles only; every view is audited.</summary>
    LocationRead,
    /// <summary>ADR-0026: allow remote wipe for one laptop for a few days. Never enough by itself: a wipe needs a requester and two approvers.</summary>
    WipePermit,
    // Platform (operator) permissions. Only roles held in the platform tenant carry them.
    PlatformTenantsRead,
    PlatformTenantsManage,
    PlatformSupportRequest,
    PlatformAuditRead,
    /// <summary>M2: upload, promote, pause and kill agent releases.</summary>
    PlatformReleasesManage,
    /// <summary>M3: the signed fleet-wide Vendor Lock kill switch.</summary>
    PlatformLockKillSwitch,
}

/// <summary>
/// The role matrix from the build prompt ("Identity, RBAC, approvals and audit"). This is the only
/// place permissions are granted. Separation of duties (requester != approver) is checked per action
/// in the owning module, on top of this matrix.
/// </summary>
public static class Rbac
{
    private static readonly Dictionary<Role, HashSet<Permission>> Matrix = new()
    {
        [Role.Auditor] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.CommandRead, Permission.PolicyRead,
            Permission.ContractRead, Permission.RecoveryRead, Permission.SecurityEventRead, Permission.AuditRead,
            Permission.AuditExport, Permission.ErpSyncRead, Permission.UsersRead,
        ],
        [Role.Technician] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.DeviceRegister, Permission.EnrollmentTokenCreate,
            Permission.QcSignOff, Permission.CommandRead, Permission.PolicyRead, Permission.CommandRequestRoutine, Permission.SecurityEventRead,
        ],
        [Role.Operations] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.DeviceRegister,
            Permission.EnrollmentTokenCreate, Permission.QcSignOff, Permission.LifecycleManage,
            Permission.DecommissionRequest, Permission.CommandRead, Permission.PolicyRead,
            Permission.ContractRead, Permission.RecoveryRead, Permission.RecoveryWrite, Permission.SecurityEventRead,
            Permission.ErpSyncRead, Permission.ErpSyncManage,
        ],
        [Role.Finance] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.ContractRead, Permission.RecoveryRead, Permission.RecoveryWrite,
            Permission.CommandRead, Permission.CommandRequestRoutine, Permission.VendorLockRequest, Permission.UnlockCodeIssue,
        ],
        [Role.SecurityAdmin] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.CommandRead,
            Permission.CommandRequestRoutine, Permission.CommandRequestSensitive, Permission.VendorLockRequest, Permission.UnlockCodeIssue, Permission.PolicyRead,
            Permission.PolicyDraft, Permission.TemplateDraft, Permission.ContractRead, Permission.RecoveryRead,
            Permission.SecurityEventRead, Permission.SecurityEventManage, Permission.AuditRead, Permission.LocationRead,
        ],
        [Role.SecurityApprover] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.CommandRead, Permission.CommandApprove,
            Permission.PolicyRead, Permission.PolicyPublish, Permission.TemplatePublish, Permission.CustomerFlagsManage,
            Permission.ContractRead, Permission.RecoveryRead, Permission.SecurityEventRead, Permission.SecurityEventManage,
            Permission.AuditRead, Permission.DecommissionVerify, Permission.UnlockCodeIssue, Permission.RecoveryCodeIssue, Permission.SecretEscrowRead,
            Permission.LocationRead, Permission.WipePermit,
        ],
        [Role.TenantAdmin] =
        [
            Permission.SelfRead, Permission.UsersRead, Permission.RolesManage, Permission.SystemConfig, Permission.SupportGrantApprove,
            Permission.ErpSyncRead, Permission.ErpSyncManage,
        ],
        [Role.TenantOwner] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.UsersRead, Permission.RolesManage, Permission.SystemConfig,
            Permission.SupportGrantApprove, Permission.AuditRead, Permission.ErpSyncRead, Permission.ErpSyncManage,
        ],
        [Role.Support] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.CommandRead, Permission.PolicyRead,
            Permission.ContractRead, Permission.RecoveryRead, Permission.SecurityEventRead,
        ],
        [Role.PlatformOwner] =
        [
            Permission.SelfRead, Permission.UsersRead, Permission.RolesManage, Permission.PlatformTenantsRead, Permission.PlatformTenantsManage,
            Permission.PlatformSupportRequest, Permission.PlatformAuditRead, Permission.AuditRead, Permission.PlatformReleasesManage,
            Permission.PlatformLockKillSwitch,
        ],
        [Role.PlatformSupport] = [Permission.SelfRead, Permission.PlatformTenantsRead, Permission.PlatformSupportRequest],
        [Role.PlatformCompliance] = [Permission.SelfRead, Permission.PlatformTenantsRead, Permission.PlatformAuditRead, Permission.AuditRead],
    };

    public static readonly IReadOnlySet<Role> PlatformRoles = new HashSet<Role> { Role.PlatformOwner, Role.PlatformSupport, Role.PlatformCompliance };

    /// <summary>Platform roles count only in the platform tenant; tenant roles only in a vendor tenant.</summary>
    public static bool FitsTenant(Role role, bool platformTenant) => PlatformRoles.Contains(role) == platformTenant;

    public static bool Allows(IEnumerable<Role> roles, Permission p) => roles.Any(r => Matrix[r].Contains(p));

    public static IReadOnlySet<Permission> PermissionsOf(Role role) => Matrix[role];
}
