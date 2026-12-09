using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Enrollment;

public sealed class EnrollmentModule : IModule
{
    public string Name => "Enrollment";
    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        EnrollmentModuleRegistration.Register(services, config);
    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app) => EnrollmentEndpoints.Map(app);
}

internal enum KeyProtection { Tpm, SoftwareDpapi }
internal enum EnrollmentStatus { Pending, Active, Revoked, Superseded }

internal sealed class Enrollment
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid EnrollmentTokenId { get; set; }
    public required string CertSerial { get; set; }
    public required string CertThumbprint { get; set; }
    public DateTimeOffset CertNotAfter { get; set; }
    public KeyProtection KeyProtection { get; set; }
    public required string AgentVersion { get; set; }
    public EnrollmentStatus Status { get; set; } = EnrollmentStatus.Pending;
    public required string EnrolledBy { get; set; }
    public DateTimeOffset EnrolledAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokeReason { get; set; }
}

internal sealed class EnrollmentToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    /// <summary>SHA-256 of the token. The token itself is shown once and never stored.</summary>
    public required string TokenHash { get; set; }
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddHours(24);
    public DateTimeOffset? UsedAt { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class EnrollmentConfig : IEntityTypeConfiguration<Enrollment>
{
    public void Configure(EntityTypeBuilder<Enrollment> b)
    {
        b.ToTable("enrollments");
        b.HasIndex(x => x.DeviceId).IsUnique().HasFilter("status = 'active'").HasDatabaseName("ux_enrollments_one_active_per_device");
        b.HasIndex(x => x.CertThumbprint).IsUnique();
        b.HasOne<EnrollmentToken>().WithMany().HasForeignKey(x => x.EnrollmentTokenId);
    }
}

internal sealed class EnrollmentTokenConfig : IEntityTypeConfiguration<EnrollmentToken>
{
    public void Configure(EntityTypeBuilder<EnrollmentToken> b)
    {
        b.ToTable("enrollment_tokens");
        b.HasIndex(x => x.TokenHash).IsUnique();
        b.HasIndex(x => x.DeviceId);
    }
}
