using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Recovery;

public sealed class RecoveryModule : IModule
{
    public string Name => "Recovery";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<IRecoveryQuery, RecoveryQuery>(services);

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app) => RecoveryEndpoints.Map(app);
}

internal sealed class RecoveryQuery(RdcDbContext db) : IRecoveryQuery
{
    public Task<int> CountOpenAsync(CancellationToken ct = default) =>
        db.Set<RecoveryCase>().CountAsync(c => c.Status != RecoveryStatus.Closed, ct);
}

internal enum RecoveryStatus { Open, UnderReview, Closed }

/// <summary>P0-minimal case record for humans. Creating or updating a case never creates a command.</summary>
internal sealed class RecoveryCase
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid? ContractId { get; set; }
    public string? ErpCaseRef { get; set; }
    public Guid OpenedBy { get; set; }
    public Guid? OwnerId { get; set; }
    public RecoveryStatus Status { get; set; } = RecoveryStatus.Open;
    /// <summary>Free text on closing (e.g. returned, resolved with customer, written off).</summary>
    public string? Disposition { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class RecoveryCaseNote : IAppendOnly
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid CaseId { get; set; }
    public Guid AuthorId { get; set; }
    public required string Body { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class RecoveryCaseConfig : IEntityTypeConfiguration<RecoveryCase>
{
    public void Configure(EntityTypeBuilder<RecoveryCase> b)
    {
        b.ToTable("recovery_cases");
        b.HasIndex(x => new { x.Status, x.CreatedAt });
        b.HasIndex(x => x.DeviceId);
    }
}

internal sealed class RecoveryCaseNoteConfig : IEntityTypeConfiguration<RecoveryCaseNote>
{
    public void Configure(EntityTypeBuilder<RecoveryCaseNote> b)
    {
        b.ToTable("recovery_case_notes");
        b.HasOne<RecoveryCase>().WithMany().HasForeignKey(x => x.CaseId);
        b.HasIndex(x => new { x.CaseId, x.CreatedAt });
    }
}
