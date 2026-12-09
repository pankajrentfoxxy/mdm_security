using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Notices;

internal static partial class Placeholders
{
    /// <summary>The only values a template can draw on; all are filled by the server.</summary>
    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.Ordinal) { "asset_id", "customer_name", "contract_id", "support_contact" };

    [GeneratedRegex(@"\{([a-z_]+)\}")]
    public static partial Regex Pattern();

    public static string? Invalid(string body) =>
        Pattern().Matches(body).Select(m => m.Groups[1].Value).FirstOrDefault(p => !Allowed.Contains(p));

    public static string Render(string body, NoticeContext ctx, string support) => Pattern().Replace(body, m => m.Groups[1].Value switch
    {
        "asset_id" => ctx.AssetId,
        "customer_name" => ctx.CustomerName ?? "",
        "contract_id" => ctx.ErpContractId ?? "",
        "support_contact" => support,
        _ => m.Value,
    });
}

internal sealed class NoticeService(RdcDbContext db, IConfiguration config) : INotices
{
    public const string QcTestText = "This is a Devisafe Everywhere test notice, shown during quality checks. No action is needed. You can close this window.";

    private string Support(NoticeContext ctx) => ctx.SupportContact ?? config["Notices:DefaultSupportContact"] ?? "your device administrator";

    public async Task<(RenderedNotice? Notice, string? Error)> RenderAsync(Guid templateId, NoticeContext ctx, CancellationToken ct = default)
    {
        var t = await db.Set<NoticeTemplate>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == templateId, ct);
        if (t is null) return (null, "template_not_found");
        if (t.Status != TemplateStatus.Published) return (null, "template_not_published");
        var support = Support(ctx);
        return (new RenderedNotice(t.Id, t.Version, Snake.ToSnake(t.Category.ToString()), Placeholders.Render(t.Body, ctx, support), support, t.ApprovedBy), null);
    }

    public RenderedNotice QcTestNotice(NoticeContext ctx) => new(null, 0, "qc_test", QcTestText, Support(ctx), null);

    public async Task RecordAsync(Guid commandId, RenderedNotice n, CancellationToken ct = default)
    {
        db.Set<Notice>().Add(new Notice
        {
            CommandId = commandId, TemplateId = n.TemplateId, TemplateVersion = n.TemplateVersion, Category = Enum.Parse<NoticeCategory>(Snake.ToPascal(n.Category)),
            RenderedText = n.Text, SupportContact = n.SupportContact, Locale = "en-IN", ApprovedBy = n.ApprovedBy,
        });
        await db.SaveChangesAsync(ct);
    }

    public Task MarkShownAsync(Guid commandId, DateTimeOffset at, CancellationToken ct = default) =>
        db.Set<Notice>().Where(n => n.CommandId == commandId && n.ShownAt == null).ExecuteUpdateAsync(u => u.SetProperty(n => n.ShownAt, at), ct);

    public Task MarkDismissedAsync(Guid commandId, DateTimeOffset at, CancellationToken ct = default) =>
        db.Set<Notice>().Where(n => n.CommandId == commandId && n.DismissedAt == null).ExecuteUpdateAsync(u => u.SetProperty(n => n.DismissedAt, at), ct);

    public async Task<NoticeRecord?> GetAsync(Guid commandId, CancellationToken ct = default) =>
        await db.Set<Notice>().AsNoTracking().Where(n => n.CommandId == commandId)
            .Select(n => new NoticeRecord(n.TemplateId, n.TemplateVersion, n.Category == NoticeCategory.QcTest ? "qc_test" : n.Category == NoticeCategory.Payment ? "payment" : "administrative",
                n.RenderedText, n.SupportContact, n.ShownAt, n.DismissedAt)).FirstOrDefaultAsync(ct);
}

/// <summary>Notice templates: drafted by Security Admin, published by a different Security Approver (step-up). Published bodies never change.</summary>
internal static class NoticeEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/notice-templates").WithTags("Notices");
        g.MapGet("", List).Produces<IReadOnlyList<NoticeTemplateDto>>().RequirePermission(Permission.PolicyRead);
        g.MapPost("", Create).Produces<NoticeTemplateDto>(201).ProducesProblem(400).RequirePermission(Permission.TemplateDraft)
            .WithSummary("Draft. Placeholders allowed: {asset_id} {customer_name} {contract_id} {support_contact}.");
        g.MapPut("/{id:guid}", Update).Produces<NoticeTemplateDto>().ProducesProblem(409).RequirePermission(Permission.TemplateDraft);
        g.MapPost("/{id:guid}/publish", Publish).Produces<NoticeTemplateDto>().ProducesProblem(403).ProducesProblem(409)
            .RequirePermission(Permission.TemplatePublish).RequireStepUp()
            .WithSummary("Approve and publish. The publisher must not be the author; replaces the published version of the same name.");
        g.MapPost("/{id:guid}/retire", Retire).Produces<NoticeTemplateDto>().ProducesProblem(409)
            .RequirePermission(Permission.TemplatePublish).RequireStepUp();
    }

    private static NoticeTemplateDto ToDto(NoticeTemplate t) => new(t.Id, t.Name, Snake.ToSnake(t.Category.ToString()), t.Body, t.Version,
        Snake.ToSnake(t.Status.ToString()), t.CreatedBy, t.CreatedAt, t.ApprovedBy, t.ApprovedAt, t.RetiredAt);

    private static bool BadReason(string? r) => string.IsNullOrWhiteSpace(r) || r.Trim().Length < 10;

    private static IResult? Validate(string? category, string? body, out NoticeCategory cat)
    {
        cat = default;
        if (!Enum.TryParse(Snake.ToPascal(category ?? ""), out cat) || cat == NoticeCategory.QcTest)
            return Problems.Of(400, "invalid_template", "category: administrative|payment.");
        if (string.IsNullOrWhiteSpace(body) || body.Length > 1000) return Problems.Of(400, "invalid_template", "body required (≤1000 characters).");
        if (Placeholders.Invalid(body) is { } p) return Problems.Of(400, "invalid_template", $"Unknown placeholder {{{p}}}.");
        return null;
    }

    private static async Task<IResult> List(RdcDbContext db, CancellationToken ct) =>
        TypedResults.Ok((await db.Set<NoticeTemplate>().AsNoTracking().OrderBy(t => t.Name).ThenByDescending(t => t.Version).Take(500).ToListAsync(ct))
            .Select(ToDto).ToList());

    private static async Task<IResult> Create(CreateNoticeTemplateRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (Validate(req.Category, req.Body, out var cat) is { } bad) return bad;
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 100) return Problems.Of(400, "invalid_template", "name required (≤100).");
        var t = new NoticeTemplate { Name = req.Name.Trim(), Category = cat, Body = req.Body.Trim(), CreatedBy = actor.UserId!.Value, CreatedAt = clock.GetUtcNow() };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Set<NoticeTemplate>().Add(t);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("notice_template.drafted", "notice_template", t.Id.ToString(),
            After: new JsonObject { ["name"] = t.Name, ["category"] = req.Category, ["body"] = t.Body }, Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/notice-templates/{t.Id}", ToDto(t));
    }

    private static async Task<IResult> Update(Guid id, UpdateNoticeTemplateRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (Validate(req.Category, req.Body, out var cat) is { } bad) return bad;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var t = await db.Set<NoticeTemplate>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (t is null) return Problems.Of(404, "template_not_found");
        if (t.Status != TemplateStatus.Draft) return Problems.Of(409, "template_not_draft", "Published templates are immutable; create a new draft.");
        var before = new JsonObject { ["category"] = Snake.ToSnake(t.Category.ToString()), ["body"] = t.Body };
        t.Category = cat;
        t.Body = req.Body.Trim();
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("notice_template.draft_updated", "notice_template", id.ToString(), before,
            new JsonObject { ["category"] = req.Category, ["body"] = t.Body }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(t));
    }

    private static async Task<IResult> Publish(Guid id, PolicyActionRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var t = await db.Set<NoticeTemplate>().FromSql($"SELECT * FROM notice_templates WHERE id = {id} FOR UPDATE").FirstOrDefaultAsync(ct);
        if (t is null) return Problems.Of(404, "template_not_found");
        if (t.Status != TemplateStatus.Draft) return Problems.Of(409, "template_not_draft");
        if (t.CreatedBy == actor.UserId) return Problems.Of(403, "self_publish", "The author of a template cannot approve it.");
        var now = clock.GetUtcNow();
        var previous = await db.Set<NoticeTemplate>().Where(x => x.Name == t.Name && x.Status == TemplateStatus.Published).ToListAsync(ct);
        foreach (var p in previous)
        {
            p.Status = TemplateStatus.Retired;
            p.RetiredAt = now;
        }
        t.Version = (await db.Set<NoticeTemplate>().Where(x => x.Name == t.Name).MaxAsync(x => (int?)x.Version, ct) ?? 0) + 1;
        t.Status = TemplateStatus.Published;
        t.ApprovedBy = actor.UserId;
        t.ApprovedAt = now;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("notice_template.published", "notice_template", id.ToString(), After: new JsonObject
        {
            ["name"] = t.Name, ["version"] = t.Version, ["body"] = t.Body, ["superseded"] = new JsonArray(previous.Select(p => (JsonNode)p.Id.ToString()).ToArray()),
        }, Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(t));
    }

    private static async Task<IResult> Retire(Guid id, PolicyActionRequest req, RdcDbContext db, IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var t = await db.Set<NoticeTemplate>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (t is null) return Problems.Of(404, "template_not_found");
        if (t.Status != TemplateStatus.Published) return Problems.Of(409, "template_not_published");
        t.Status = TemplateStatus.Retired;
        t.RetiredAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("notice_template.retired", "notice_template", id.ToString(), Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(t));
    }
}
