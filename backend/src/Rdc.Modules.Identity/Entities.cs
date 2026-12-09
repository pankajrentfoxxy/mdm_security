using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Contracts;

namespace Rdc.Modules.Identity;

internal enum UserStatus { Active, Disabled }

internal sealed class User
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string IdpSubject { get; set; }
    public required string Email { get; set; }
    public required string DisplayName { get; set; }
    public UserStatus Status { get; set; } = UserStatus.Active;
    /// <summary>Sealed emergency account (break-glass runbook). Disabled by default.</summary>
    public bool IsBreakGlass { get; set; }
    public DateTimeOffset? LastAuthAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Grants are never edited; revocation sets revoked_at/revoked_by (history is kept).</summary>
internal sealed class RoleAssignment
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public Role Role { get; set; }
    public Guid GrantedBy { get; set; }
    public DateTimeOffset GrantedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAt { get; set; }
    public required string Reason { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? RevokedBy { get; set; }
    public string? RevokeReason { get; set; }

    public bool IsActive(DateTimeOffset now) => RevokedAt is null && (ExpiresAt is null || ExpiresAt > now);
}

internal sealed class UserConfig : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> b)
    {
        b.ToTable("users");
        b.HasIndex(x => x.IdpSubject).IsUnique();
    }
}

internal sealed class RoleAssignmentConfig : IEntityTypeConfiguration<RoleAssignment>
{
    public void Configure(EntityTypeBuilder<RoleAssignment> b)
    {
        b.ToTable("role_assignments", t => t.HasCheckConstraint("ck_role_assignments_no_self_grant", "granted_by <> user_id"));
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => new { x.UserId, x.Role }).IsUnique().HasFilter("revoked_at IS NULL")
            .HasDatabaseName("ux_role_assignments_one_open_grant");
    }
}
