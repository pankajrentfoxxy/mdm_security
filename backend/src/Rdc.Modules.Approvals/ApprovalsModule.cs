using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Approvals;

public sealed class ApprovalsModule : IModule
{
    public string Name => "Approvals";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<IApprovalStore, ApprovalStore>(services);
}

internal sealed class ApprovalStore(RdcDbContext db, TimeProvider clock) : IApprovalStore
{
    public async Task<bool> TryRecordAsync(Guid commandId, Guid approverId, bool approved, string? comment, DateTimeOffset stepUpAuthAt,
        CancellationToken ct = default)
    {
        if (await db.Set<Approval>().AnyAsync(a => a.CommandId == commandId && a.ApproverId == approverId, ct)) return false;
        db.Set<Approval>().Add(new Approval
        {
            CommandId = commandId, ApproverId = approverId, Decision = approved ? ApprovalDecision.Approved : ApprovalDecision.Rejected,
            Comment = comment, StepUpAuthAt = stepUpAuthAt, DecidedAt = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<ApprovalRecord>> ListAsync(Guid commandId, CancellationToken ct = default) =>
        await db.Set<Approval>().AsNoTracking().Where(a => a.CommandId == commandId).OrderBy(a => a.DecidedAt)
            .Select(a => new ApprovalRecord(a.ApproverId, a.Decision == ApprovalDecision.Approved, a.Comment, a.StepUpAuthAt, a.DecidedAt)).ToListAsync(ct);
}

internal enum ApprovalDecision { Approved, Rejected }

/// <summary>
/// One decision per approver per command. approver_id must differ from the command's requested_by:
/// enforced by a DB trigger (rdc_approvals_no_self_approval) and by the service. Append-only.
/// </summary>
internal sealed class Approval : IAppendOnly
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid CommandId { get; set; }
    public Guid ApproverId { get; set; }
    public ApprovalDecision Decision { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset StepUpAuthAt { get; set; }
    public DateTimeOffset DecidedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class ApprovalConfig : IEntityTypeConfiguration<Approval>
{
    public void Configure(EntityTypeBuilder<Approval> b)
    {
        b.ToTable("approvals");
        b.HasIndex(x => new { x.CommandId, x.ApproverId }).IsUnique();
    }
}
