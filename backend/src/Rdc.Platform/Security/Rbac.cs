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
        [Role.ItSupport] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.CommandRead, Permission.PolicyRead,
            Permission.CommandRequestRoutine, Permission.SecurityEventRead,
        ],
        [Role.Operations] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.DeviceRegister,
            Permission.EnrollmentTokenCreate, Permission.QcSignOff, Permission.LifecycleManage,
            Permission.DecommissionRequest, Permission.DecommissionVerify, Permission.CommandRead, Permission.PolicyRead,
            Permission.ContractRead, Permission.RecoveryRead, Permission.RecoveryWrite, Permission.SecurityEventRead,
            Permission.ErpSyncRead, Permission.ErpSyncManage,
        ],
        [Role.Finance] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.ContractRead, Permission.RecoveryRead, Permission.RecoveryWrite,
        ],
        [Role.SecurityAdmin] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.CommandRead,
            Permission.CommandRequestRoutine, Permission.CommandRequestSensitive, Permission.PolicyRead,
            Permission.PolicyDraft, Permission.TemplateDraft, Permission.ContractRead, Permission.RecoveryRead,
            Permission.SecurityEventRead, Permission.SecurityEventManage, Permission.AuditRead,
        ],
        [Role.SecurityApprover] =
        [
            Permission.SelfRead, Permission.FleetRead, Permission.DeviceRead, Permission.CommandRead, Permission.CommandApprove,
            Permission.PolicyRead, Permission.PolicyPublish, Permission.TemplatePublish, Permission.CustomerFlagsManage,
            Permission.ContractRead, Permission.RecoveryRead, Permission.SecurityEventRead, Permission.SecurityEventManage,
            Permission.AuditRead, Permission.DecommissionVerify,
        ],
        [Role.PlatformAdmin] =
        [
            Permission.SelfRead, Permission.UsersRead, Permission.RolesManage, Permission.SystemConfig,
            Permission.ErpSyncRead, Permission.ErpSyncManage,
        ],
    };

    public static bool Allows(IEnumerable<Role> roles, Permission p) => roles.Any(r => Matrix[r].Contains(p));

    public static IReadOnlySet<Permission> PermissionsOf(Role role) => Matrix[role];
}
