using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Devices;

/// <summary>
/// CRM facts applied by the ERP inbox (RDC-008). Runs inside the inbox transaction. It changes registry data and
/// assignments only: nothing here can create a command, a notice or a lock.
/// </summary>
internal sealed class AssetSync(RdcDbContext db, IAuditLog audit) : IAssetSync
{
    private static readonly LifecycleState[] Dispatchable = [LifecycleState.InStock, LifecycleState.Provisioning, LifecycleState.QcPassed];

    public async Task<SyncOutcome> UpsertAsync(AssetUpsert a, CancellationToken ct = default)
    {
        var serial = Device.NormaliseSerial(a.SerialNumber);
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.RentfoxxyAssetId == a.AssetId, ct);
        if (await db.Set<Device>().AnyAsync(x => x.SerialNumber == serial && x.RentfoxxyAssetId != a.AssetId, ct))
            return new("serial_conflict");
        if (d is null)
        {
            d = new Device { RentfoxxyAssetId = a.AssetId, SerialNumber = serial, Manufacturer = a.Manufacturer, Model = a.Model };
            db.Set<Device>().Add(d);
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("device.registered", "device", d.Id.ToString(), After: new JsonObject
            {
                ["rentfoxxy_asset_id"] = d.RentfoxxyAssetId, ["serial_number"] = serial, ["manufacturer"] = d.Manufacturer, ["model"] = d.Model,
            }, Reason: "CRM asset sync"), ct);
            return SyncOutcome.Ok;
        }
        // The serial is the identity the agent's enrollment was bound to: the CRM may not re-point an enrolled asset at another machine.
        if (d.SerialNumber != serial && d.CurrentEnrollmentId is not null) return new("serial_conflict");
        if (d.SerialNumber == serial && d.Manufacturer == a.Manufacturer && d.Model == a.Model) return SyncOutcome.Ok;
        var before = new JsonObject { ["serial_number"] = d.SerialNumber, ["manufacturer"] = d.Manufacturer, ["model"] = d.Model };
        (d.SerialNumber, d.Manufacturer, d.Model) = (serial, a.Manufacturer, a.Model);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.updated", "device", d.Id.ToString(), before,
            new JsonObject { ["serial_number"] = serial, ["manufacturer"] = a.Manufacturer, ["model"] = a.Model }, "CRM asset sync"), ct);
        return SyncOutcome.Ok;
    }

    public async Task<SyncOutcome> DispatchAsync(string assetId, Guid contractId, Guid customerId, DateTimeOffset at, CancellationToken ct = default)
    {
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.RentfoxxyAssetId == assetId, ct);
        if (d is null) return new("asset_not_found", Retryable: true);
        var history = await db.Set<Assignment>().Where(x => x.DeviceId == d.Id).ToListAsync(ct);
        var active = history.FirstOrDefault(x => x.Status == AssignmentStatus.Active);
        if (active is not null)
            return active.ContractId == contractId ? SyncOutcome.Ok : new("already_assigned"); // re-delivery, or a reassignment without a return
        if (history.Any(x => x.ReturnedAt >= at)) return new(Stale: true); // a later return already applied
        if (!Dispatchable.Contains(d.LifecycleState)) return new("invalid_lifecycle");
        var from = d.LifecycleState;
        db.Set<Assignment>().Add(new Assignment { DeviceId = d.Id, ContractId = contractId, CustomerId = customerId, DispatchedAt = at });
        d.LifecycleState = LifecycleState.Dispatched;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.dispatched", "device", d.Id.ToString(),
            new JsonObject { ["lifecycle_state"] = Snake.ToSnake(from.ToString()) },
            new JsonObject { ["lifecycle_state"] = "dispatched", ["contract_id"] = contractId.ToString(), ["customer_id"] = customerId.ToString(), ["source"] = "crm" },
            "CRM dispatch"), ct);
        return SyncOutcome.Ok;
    }

    public async Task<SyncOutcome> ReturnAsync(string assetId, DateTimeOffset at, CancellationToken ct = default)
    {
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.RentfoxxyAssetId == assetId, ct);
        if (d is null) return new("asset_not_found", Retryable: true);
        var active = await db.Set<Assignment>().FirstOrDefaultAsync(x => x.DeviceId == d.Id && x.Status == AssignmentStatus.Active, ct);
        if (active is null) return d.LifecycleState == LifecycleState.Returned ? SyncOutcome.Ok : new(Stale: true);
        if (active.DispatchedAt > at) return new(Stale: true);
        active.Status = AssignmentStatus.Closed;
        active.ReturnedAt = at;
        active.ClosedBy = "crm";
        d.LifecycleState = LifecycleState.Returned;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.returned", "device", d.Id.ToString(),
            new JsonObject { ["lifecycle_state"] = "dispatched", ["contract_id"] = active.ContractId.ToString() },
            new JsonObject { ["lifecycle_state"] = "returned", ["source"] = "crm" }, "CRM return"), ct);
        return SyncOutcome.Ok;
    }

    public async Task<IReadOnlyList<AssetState>> ListAsync(IReadOnlyCollection<string> assetIds, CancellationToken ct = default)
    {
        var rows = await db.Set<Device>().AsNoTracking().Where(d => assetIds.Contains(d.RentfoxxyAssetId))
            .Select(d => new
            {
                d.Id, d.RentfoxxyAssetId, d.SerialNumber, d.LifecycleState,
                Contract = db.Set<Assignment>().Where(a => a.DeviceId == d.Id && a.Status == AssignmentStatus.Active).Select(a => (Guid?)a.ContractId).FirstOrDefault(),
            }).ToListAsync(ct);
        return rows.Select(r => new AssetState(r.Id, r.RentfoxxyAssetId, r.SerialNumber, Snake.ToSnake(r.LifecycleState.ToString()), r.Contract)).ToList();
    }
}
