using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Erp;

internal static class ErpRegistration
{
    public static void Register(IServiceCollection s, IConfiguration config)
    {
        s.AddScoped<ICustomerDirectory, CustomerDirectory>();
        s.Configure<ErpOptions>(config.GetSection("Erp"));
        s.AddScoped<IErpOutbound, ErpOutbound>();
        s.AddScoped<InboxProcessor>();
        s.AddHttpClient("crm", c => c.Timeout = TimeSpan.FromSeconds(15));
        s.AddSingleton<ErpWorker>();
        s.AddHostedService(sp => sp.GetRequiredService<ErpWorker>());
    }
}

internal sealed class CustomerDirectory(RdcDbContext db) : ICustomerDirectory
{
    public async Task<ContractTerms?> GetContractAsync(Guid contractId, CancellationToken ct = default)
    {
        var row = await (from k in db.Set<RentalContract>().AsNoTracking()
                         join c in db.Set<Customer>().AsNoTracking() on k.CustomerId equals c.Id
                         where k.Id == contractId
                         select new { k, c }).FirstOrDefaultAsync(ct);
        if (row is null) return null;
        // Per-contract overrides win; otherwise the customer flag. Defaults are deny (D4).
        return new ContractTerms(row.k.Id, row.k.ErpContractId, row.k.Status, row.c.Id, row.c.Name,
            row.k.LockAllowed ?? row.c.LockAllowed, row.k.NoticesAllowed ?? row.c.NoticesAllowed, row.c.ManagementDisclosed,
            Snake.ToSnake(row.c.ManagementModel.ToString()), row.c.SupportContact);
    }

    public Task<int> CountOpenOverdueAsync(CancellationToken ct = default) =>
        db.Set<RentalContract>().CountAsync(k => k.OverdueCaseStatus == "open", ct);
}

/// <summary>
/// Interim manual entry of customers and contracts so pilots can run before the CRM sync (Phase 3) exists.
/// Switch off with Erp:ManualEntry=false once the sync is the source of truth.
/// </summary>
internal static class ErpEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/customers").WithTags("Customers");
        g.MapGet("", List).Produces<IReadOnlyList<CustomerDto>>().RequirePermission(Permission.ContractRead);
        g.MapPost("", Create).Produces<CustomerDto>(201).ProducesProblem(409).RequirePermission(Permission.ErpSyncManage)
            .WithSummary("Interim manual entry (until the CRM sync). Flags start as deny.");
        g.MapPut("/{id:guid}/flags", SetFlags).Produces<CustomerDto>().ProducesProblem(404)
            .RequirePermission(Permission.CustomerFlagsManage).RequireStepUp()
            .WithSummary("Customer consent flags (D4): management disclosed, notices allowed, lock allowed. Step-up, reason, audited.");
        g.MapGet("/{id:guid}/contracts", Contracts).Produces<IReadOnlyList<ContractDto>>().ProducesProblem(404).RequirePermission(Permission.ContractRead);
        app.MapGet("/v1/contracts/overdue-cases", Overdue).WithTags("Customers").Produces<IReadOnlyList<ContractDto>>().RequirePermission(Permission.ContractRead)
            .WithSummary("Contracts with a CRM overdue case reference (Recovery tile). Reference only: RDC takes no action on these.");
        g.MapPost("/{id:guid}/contracts", CreateContract).Produces<ContractDto>(201).ProducesProblem(409)
            .RequirePermission(Permission.ErpSyncManage);
    }

    private static CustomerDto ToDto(Customer c) => new(c.Id, c.ErpCustomerId, c.Name, Snake.ToSnake(c.ManagementModel.ToString()),
        c.ManagementDisclosed, c.NoticesAllowed, c.LockAllowed, c.SupportContact, c.FlagsUpdatedBy, c.FlagsUpdatedAt);

    private static ContractDto ToDto(RentalContract k, string? customerName = null) => new(k.Id, k.ErpContractId, k.CustomerId, k.Status, k.StartDate,
        k.EndDate, k.LockAllowed, k.NoticesAllowed, k.ErpOverdueCaseRef, k.OverdueCaseStatus, k.OverdueCaseAt, customerName);

    private static async Task<IResult> Overdue(RdcDbContext db, CancellationToken ct) =>
        TypedResults.Ok((await (from k in db.Set<RentalContract>().AsNoTracking()
                                join c in db.Set<Customer>().AsNoTracking() on k.CustomerId equals c.Id
                                where k.ErpOverdueCaseRef != null
                                orderby k.OverdueCaseAt descending
                                select new { k, c.Name }).Take(500).ToListAsync(ct)).Select(x => ToDto(x.k, x.Name)).ToList());

    private static IResult? ManualEntryGuard(IConfiguration config) =>
        config.GetValue("Erp:ManualEntry", true) ? null : Problems.Of(409, "manual_entry_disabled", "Customers and contracts come from the CRM sync.");

    private static bool BadReason(string? r) => string.IsNullOrWhiteSpace(r) || r.Trim().Length < 10;

    private static async Task<IResult> List(RdcDbContext db, CancellationToken ct) =>
        TypedResults.Ok((await db.Set<Customer>().AsNoTracking().OrderBy(c => c.Name).Take(500).ToListAsync(ct)).Select(ToDto).ToList());

    private static async Task<IResult> Create(CreateCustomerRequest req, RdcDbContext db, IAuditLog audit, IConfiguration config, CancellationToken ct)
    {
        if (ManualEntryGuard(config) is { } off) return off;
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (string.IsNullOrWhiteSpace(req.ErpCustomerId) || string.IsNullOrWhiteSpace(req.Name)) return Problems.Of(400, "invalid_customer");
        if (!Enum.TryParse<ManagementModel>(Snake.ToPascal(req.ManagementModel ?? ""), out var model)) return Problems.Of(400, "invalid_management_model");
        var c = new Customer { ErpCustomerId = req.ErpCustomerId.Trim(), Name = req.Name.Trim(), ManagementModel = model, SupportContact = req.SupportContact?.Trim() };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Set<Customer>().Add(c);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.Of(409, "customer_exists");
        }
        await audit.AppendAsync(new AuditEntry("customer.created", "customer", c.Id.ToString(),
            After: new JsonObject { ["erp_customer_id"] = c.ErpCustomerId, ["name"] = c.Name, ["management_model"] = req.ManagementModel }, Reason: req.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/customers/{c.Id}", ToDto(c));
    }

    private static async Task<IResult> SetFlags(Guid id, CustomerFlagsRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor,
        TimeProvider clock, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await db.Set<Customer>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return Problems.Of(404, "customer_not_found");
        var before = new JsonObject { ["management_disclosed"] = c.ManagementDisclosed, ["notices_allowed"] = c.NoticesAllowed, ["lock_allowed"] = c.LockAllowed };
        c.ManagementDisclosed = req.ManagementDisclosed;
        c.NoticesAllowed = req.NoticesAllowed;
        c.LockAllowed = req.LockAllowed;
        c.FlagsUpdatedBy = actor.Id;
        c.FlagsUpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("customer.flags_changed", "customer", id.ToString(), before,
            new JsonObject { ["management_disclosed"] = c.ManagementDisclosed, ["notices_allowed"] = c.NoticesAllowed, ["lock_allowed"] = c.LockAllowed },
            req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(c));
    }

    private static async Task<IResult> Contracts(Guid id, RdcDbContext db, CancellationToken ct) =>
        !await db.Set<Customer>().AnyAsync(c => c.Id == id, ct) ? Problems.Of(404, "customer_not_found") : TypedResults.Ok((await db.Set<RentalContract>().AsNoTracking().Where(k => k.CustomerId == id).OrderBy(k => k.ErpContractId).ToListAsync(ct))
            .Select(k => ToDto(k)).ToList());

    private static async Task<IResult> CreateContract(Guid id, CreateContractRequest req, RdcDbContext db, IAuditLog audit, IConfiguration config,
        CancellationToken ct)
    {
        if (ManualEntryGuard(config) is { } off) return off;
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (string.IsNullOrWhiteSpace(req.ErpContractId) || string.IsNullOrWhiteSpace(req.Status)) return Problems.Of(400, "invalid_contract");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Set<Customer>().AnyAsync(c => c.Id == id, ct)) return Problems.Of(404, "customer_not_found");
        var k = new RentalContract
        {
            ErpContractId = req.ErpContractId.Trim(), CustomerId = id, Status = req.Status.Trim().ToLowerInvariant(),
            StartDate = req.StartDate, EndDate = req.EndDate, LockAllowed = req.LockAllowed, NoticesAllowed = req.NoticesAllowed,
        };
        db.Set<RentalContract>().Add(k);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.Of(409, "contract_exists");
        }
        await audit.AppendAsync(new AuditEntry("contract.created", "contract", k.Id.ToString(), After: new JsonObject
        {
            ["erp_contract_id"] = k.ErpContractId, ["customer_id"] = id.ToString(), ["status"] = k.Status,
            ["lock_allowed"] = k.LockAllowed, ["notices_allowed"] = k.NoticesAllowed,
        }, Reason: req.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/customers/{id}/contracts", ToDto(k));
    }
}
