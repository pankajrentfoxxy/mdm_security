using Rdc.Contracts;
using Rdc.Platform.Security;

namespace Rdc.UnitTests;

/// <summary>"Explicitly denied" column of the role table. Phase 3 adds one HTTP 403 test per denied cell.</summary>
public class RbacTests
{
    public static TheoryData<Role, Permission> DeniedCells => new()
    {
        { Role.Auditor, Permission.CommandRequestRoutine },
        { Role.Auditor, Permission.CommandRequestSensitive },
        { Role.Auditor, Permission.CommandApprove },
        { Role.Technician, Permission.CommandRequestSensitive },
        { Role.Technician, Permission.CommandApprove },
        { Role.Technician, Permission.PolicyPublish },
        { Role.Operations, Permission.CommandApprove },
        { Role.Operations, Permission.CommandRequestSensitive },
        // ADR-0022: Finance (collections) now sees devices and may request Vendor Lock; it still cannot request sensitive commands or approve.
        { Role.Finance, Permission.CommandRequestSensitive },
        { Role.Finance, Permission.CommandApprove },
        { Role.SecurityAdmin, Permission.CommandApprove },
        { Role.SecurityAdmin, Permission.PolicyPublish },
        { Role.SecurityAdmin, Permission.TemplatePublish },
        { Role.SecurityApprover, Permission.CommandRequestSensitive },
        { Role.TenantAdmin, Permission.CommandRequestRoutine },
        { Role.TenantAdmin, Permission.CommandRequestSensitive },
        { Role.TenantAdmin, Permission.CommandApprove },
    };

    [Theory]
    [MemberData(nameof(DeniedCells))]
    public void Denied_cells_are_denied(Role role, Permission p) => Assert.False(Rbac.Allows([role], p));

    [Fact]
    public void Only_security_admin_can_request_sensitive_commands() =>
        Assert.Equal([Role.SecurityAdmin], Enum.GetValues<Role>().Where(r => Rbac.Allows([r], Permission.CommandRequestSensitive)));

    [Fact]
    public void Only_security_approver_can_approve() =>
        Assert.Equal([Role.SecurityApprover], Enum.GetValues<Role>().Where(r => Rbac.Allows([r], Permission.CommandApprove)));

    [Fact]
    public void Every_role_is_in_the_matrix_and_can_read_self()
    {
        foreach (var r in Enum.GetValues<Role>()) Assert.True(Rbac.Allows([r], Permission.SelfRead));
    }

    [Fact]
    public void No_role_means_no_access() =>
        Assert.All(Enum.GetValues<Permission>(), p => Assert.False(Rbac.Allows([], p)));
}
