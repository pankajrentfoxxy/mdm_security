using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Notices;

public sealed class NoticesModule : IModule
{
    public string Name => "Notices";
}

internal enum NoticeCategory { Administrative, Payment }
internal enum TemplateStatus { Draft, Published, Retired }

internal sealed class NoticeTemplate
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public NoticeCategory Category { get; set; }
    /// <summary>Body with {placeholders}. Only published (approved) templates can be sent.</summary>
    public required string Body { get; set; }
    public int Version { get; set; }
    public TemplateStatus Status { get; set; } = TemplateStatus.Draft;
    public Guid CreatedBy { get; set; }
    public Guid? ApprovedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class Notice
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TemplateId { get; set; }
    public Guid CommandId { get; set; }
    public required string RenderedText { get; set; }
    public required string Locale { get; set; }
    public Guid? ApprovedBy { get; set; }
    public DateTimeOffset? ShownAt { get; set; }
    public DateTimeOffset? DismissedAt { get; set; }
}

internal sealed class NoticeTemplateConfig : IEntityTypeConfiguration<NoticeTemplate>
{
    public void Configure(EntityTypeBuilder<NoticeTemplate> b)
    {
        b.ToTable("notice_templates", t => t.HasCheckConstraint("ck_notice_templates_approver_not_author", "approved_by IS NULL OR approved_by <> created_by"));
        b.HasIndex(x => new { x.Name, x.Version }).IsUnique();
    }
}

internal sealed class NoticeConfig : IEntityTypeConfiguration<Notice>
{
    public void Configure(EntityTypeBuilder<Notice> b)
    {
        b.ToTable("notices");
        b.HasOne<NoticeTemplate>().WithMany().HasForeignKey(x => x.TemplateId);
        b.HasIndex(x => x.CommandId).IsUnique();
    }
}
