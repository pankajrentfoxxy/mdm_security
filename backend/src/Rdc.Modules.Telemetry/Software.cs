using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Telemetry;

/// <summary>One machine-wide installed program as last reported (ADR-0025). Only the latest list is kept, never a history.</summary>
internal sealed class InstalledSoftware
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public required string Name { get; set; }
    public string? Version { get; set; }
    public string? Publisher { get; set; }
    public DateTimeOffset ReportedAt { get; set; }
}

internal sealed class InstalledSoftwareConfig : IEntityTypeConfiguration<InstalledSoftware>
{
    public void Configure(EntityTypeBuilder<InstalledSoftware> b)
    {
        b.ToTable("installed_software");
        b.HasIndex(x => new { x.DeviceId, x.Name });
        b.HasIndex(x => x.Name);
    }
}

internal sealed class SoftwareStore(RdcDbContext db) : ISoftwareInventory
{
    public Task<int> DeleteAllAsync(CancellationToken ct = default) => db.Set<InstalledSoftware>().ExecuteDeleteAsync(ct);
}

internal static class SoftwareEndpoints
{
    /// <summary>
    /// Asked of the device only when the organisation opted in and, for a device with a customer, the contract discloses management.
    /// </summary>
    public static bool Allowed(TenantInfo? tenant, DeviceRef? d, ContractTerms? terms) =>
        tenant is { SoftwareInventoryEnabled: true } && d is not null && (d.ActiveContractId is null || terms is { ManagementDisclosed: true });

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/agents/software", FromAgent).Accepts<JsonObject>("application/json").Produces(202).ProducesProblem(400).ProducesProblem(409)
            .AgentEndpoint().WithTags("Agent").WithSummary("Machine-wide installed software; replaces the previous list. 409 when the organisation has it switched off.");
        app.MapGet("/v1/devices/{id:guid}/software", ForDevice).Produces<DeviceSoftwareDto>().ProducesProblem(404).RequirePermission(Permission.DeviceRead)
            .WithTags("Software");
        app.MapGet("/v1/software", Fleet).Produces<List<SoftwareSummaryDto>>().RequirePermission(Permission.DeviceRead).WithTags("Software")
            .WithSummary("Installed software across all devices with the number of devices, most common first (at most 500). q searches name and publisher.");
        app.MapGet("/v1/software/devices", Devices).Produces<List<SoftwareDeviceDto>>().RequirePermission(Permission.DeviceRead)
            .WithTags("Software").WithSummary("Devices that have a program (exact name, optionally one version). At most 500.");
    }

    private static async Task<IResult> FromAgent(HttpRequest request, DeviceContext device, RdcDbContext db, ITenants tenants, TenantContext tenant,
        IDeviceRegistry devices, ICustomerDirectory customers, TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await SchemaGate.ReadAsync(request, ct, sizeFactor: 16);
        if (error is not null) return error;
        if (SchemaGate.Check(SchemaGate.Software, body) is { } invalid) return invalid;
        var id = device.Required.DeviceId;
        var d = await devices.FindAsync(id, ct);
        var terms = d?.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null;
        if (!Allowed(await tenants.GetAsync(tenant.Required, ct), d, terms))
            return Problems.Of(409, "software_inventory_disabled", "The organisation has not switched software inventory on for this device.");

        var now = clock.GetUtcNow();
        static string? Str(JsonElement e, string n) => e.GetProperty(n).ValueKind == JsonValueKind.String ? e.GetProperty(n).GetString() : null;
        var rows = body.GetProperty("items").EnumerateArray().Select(e => new InstalledSoftware
        {
            DeviceId = id, Name = Str(e, "name")!, Version = Str(e, "version"), Publisher = Str(e, "publisher"), ReportedAt = now,
        }).DistinctBy(s => (s.Name, s.Version)).ToList();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // ponytail: the whole list is rewritten on each daily report (about 100 rows); compare first if that ever shows up in DB load.
        await db.Set<InstalledSoftware>().Where(s => s.DeviceId == id).ExecuteDeleteAsync(ct);
        db.Set<InstalledSoftware>().AddRange(rows);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.Accepted((string?)null, new { accepted = rows.Count });
    }

    private static async Task<IResult> ForDevice(Guid id, RdcDbContext db, IDeviceRegistry devices, CancellationToken ct)
    {
        if (await devices.FindAsync(id, ct) is null) return Problems.Of(404, "device_not_found");
        var rows = await db.Set<InstalledSoftware>().AsNoTracking().Where(s => s.DeviceId == id).OrderBy(s => s.Name).ThenBy(s => s.Version).ToListAsync(ct);
        return TypedResults.Ok(new DeviceSoftwareDto(rows.Count == 0 ? null : rows[0].ReportedAt,
            rows.Select(s => new SoftwareItemDto(s.Name, s.Version, s.Publisher)).ToList()));
    }

    private static async Task<IResult> Fleet(RdcDbContext db, CancellationToken ct, [FromQuery(Name = "q")] string? q = null)
    {
        var rows = db.Set<InstalledSoftware>().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var like = "%" + q.Trim() + "%"; // ponytail: a typed % or _ only widens the match (still parameterised)
            rows = rows.Where(s => EF.Functions.ILike(s.Name, like) || EF.Functions.ILike(s.Publisher ?? "", like));
        }
        var top = await rows.GroupBy(s => new { s.Name, s.Version }).Select(g => new { g.Key.Name, g.Key.Version, Publisher = g.Max(s => s.Publisher),
            Devices = g.Select(s => s.DeviceId).Distinct().Count() }).OrderByDescending(x => x.Devices).ThenBy(x => x.Name).Take(500).ToListAsync(ct);
        return TypedResults.Ok(top.Select(x => new SoftwareSummaryDto(x.Name, x.Version, x.Publisher, x.Devices)).ToList());
    }

    private static async Task<IResult> Devices(RdcDbContext db, IDeviceRegistry devices, CancellationToken ct,
        [FromQuery(Name = "name")] string? name = null, [FromQuery(Name = "version")] string? version = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return TypedResults.Ok(new List<SoftwareDeviceDto>());
        var rows = await db.Set<InstalledSoftware>().AsNoTracking().Where(s => s.Name == name && (version == null || s.Version == version))
            .OrderBy(s => s.DeviceId).Take(500).ToListAsync(ct);
        var assets = await devices.AssetIdsAsync(rows.Select(r => r.DeviceId).Distinct().ToList(), ct);
        return TypedResults.Ok(rows.Select(r => new SoftwareDeviceDto(r.DeviceId, assets.GetValueOrDefault(r.DeviceId), r.Version, r.ReportedAt)).ToList());
    }
}
