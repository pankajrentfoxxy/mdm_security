using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Approvals;

public sealed class ApprovalsModule : IModule
{
    public string Name => "Approvals";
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
