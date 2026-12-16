using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.VisualBasic.FileIO;
using Npgsql;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Devices;

/// <summary>Bulk import, the security baseline across the fleet, and the fleet CSV export (ADR-0025).</summary>
internal static class FleetEndpoints
{
    public const int MaxImportRows = 2000;
    private const int MaxCsvChars = 400_000;
    private const int MaxExportRows = 20_000;
    private static readonly string[] Columns = ["asset_id", "serial_number", "manufacturer", "model", "business_critical"];

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/devices/import", Import).Produces<ImportDevicesResult>().ProducesProblem(400).ProducesProblem(409)
            .RequirePermission(Permission.DeviceRegister).WithTags("Devices")
            .WithSummary("Register many devices from CSV (asset_id, serial_number, manufacturer, model, business_critical). All or nothing; dry_run only checks.");
        app.MapGet("/v1/fleet/compliance", Compliance).Produces<ComplianceDto>().RequirePermission(Permission.DeviceRead).WithTags("Fleet")
            .WithSummary("Security baseline across enrolled devices. Read-only: it reports what devices said, and changes nothing on them.");
        app.MapGet("/v1/fleet/export", Export).Produces(200, contentType: "text/csv").ProducesProblem(400).ProducesProblem(413)
            .RequirePermission(Permission.DeviceRead).RequireStepUp().WithTags("Fleet").WithSummary("Every device with its tracking and security state, as CSV. Recorded in the audit log.");
    }

    internal sealed record Row(int Line, string AssetId, string Serial, string Manufacturer, string Model, bool BusinessCritical);

    /// <summary>Reads the CSV with a header row. Column order is free; unknown columns are refused so that a typo is not silently dropped.</summary>
    internal static (List<Row> Rows, List<ImportRowErrorDto> Errors) Parse(string csv)
    {
        var rows = new List<Row>();
        var errors = new List<ImportRowErrorDto>();
        using var p = new TextFieldParser(new StringReader(csv.TrimStart('﻿'))) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = true };
        p.SetDelimiters(",");
        string[]? header = null;
        while (!p.EndOfData && errors.Count < 100)
        {
            string[] f;
            var line = (int)p.LineNumber; // the line about to be read; -1 at the end
            try { f = p.ReadFields() ?? []; }
            catch (MalformedLineException)
            {
                errors.Add(new((int)p.ErrorLineNumber, "malformed_line", "This line is not valid CSV (check the quotes)."));
                continue;
            }
            if (header is null)
            {
                header = [.. f.Select(x => x.ToLowerInvariant())];
                if (Columns.Take(4).Except(header).FirstOrDefault() is { } missing) return ([], [new(line, "missing_column", $"Column {missing} is missing.")]);
                if (header.Except(Columns).FirstOrDefault() is { } extra) return ([], [new(line, "unknown_column", $"Column \"{extra}\" is not known. Use: {string.Join(", ", Columns)}.")]);
                if (header.Distinct().Count() != header.Length) return ([], [new(line, "duplicate_column", "A column appears twice.")]);
                continue;
            }
            if (f.Length != header.Length) { errors.Add(new(line, "wrong_column_count", $"Expected {header.Length} values, found {f.Length}.")); continue; }
            string V(string c) => Array.IndexOf(header, c) is >= 0 and var i ? f[i].Trim() : "";
            var critical = V("business_critical").ToLowerInvariant();
            if (DeviceEndpoints.Blank(V("asset_id"), 64) || DeviceEndpoints.Blank(V("serial_number"), 64) || DeviceEndpoints.Blank(V("manufacturer"), 100) || DeviceEndpoints.Blank(V("model"), 100))
                errors.Add(new(line, "invalid_device", "Asset ID, serial (≤64), manufacturer and model (≤100) are required."));
            else if (critical is not ("" or "true" or "false" or "yes" or "no"))
                errors.Add(new(line, "invalid_business_critical", "business_critical must be yes, no, true, false or empty."));
            else rows.Add(new Row(line, V("asset_id"), Device.NormaliseSerial(V("serial_number")), V("manufacturer"), V("model"), critical is "true" or "yes"));
        }
        if (header is null) errors.Add(new(1, "empty_file", "The file has no header row."));
        foreach (var dup in rows.GroupBy(r => r.AssetId).Where(g => g.Count() > 1).SelectMany(g => g.Skip(1)))
            errors.Add(new(dup.Line, "duplicate_asset_in_file", $"Asset {dup.AssetId} appears more than once in this file."));
        foreach (var dup in rows.GroupBy(r => r.Serial).Where(g => g.Count() > 1).SelectMany(g => g.Skip(1)))
            errors.Add(new(dup.Line, "duplicate_serial_in_file", $"Serial {dup.Serial} appears more than once in this file."));
        return (rows, errors);
    }

    private static async Task<IResult> Import(ImportDevicesRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if ((req.Reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        if (string.IsNullOrWhiteSpace(req.Csv) || req.Csv.Length > MaxCsvChars) return Problems.Of(400, "invalid_csv", $"Send between 1 and {MaxImportRows} devices per file.");
        var (rows, errors) = Parse(req.Csv);
        if (rows.Count > MaxImportRows) return Problems.Of(400, "too_many_rows", $"At most {MaxImportRows} devices per file.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var assets = rows.Select(r => r.AssetId).ToList();
        var serials = rows.Select(r => r.Serial).ToList();
        var known = await db.Set<Device>().AsNoTracking().Where(d => assets.Contains(d.RentfoxxyAssetId) || serials.Contains(d.SerialNumber))
            .Select(d => new { d.RentfoxxyAssetId, d.SerialNumber }).ToListAsync(ct);
        var byAsset = known.ToDictionary(k => k.RentfoxxyAssetId, k => k.SerialNumber);
        var bySerial = known.ToDictionary(k => k.SerialNumber, k => k.RentfoxxyAssetId);
        var fresh = new List<Row>();
        foreach (var r in rows)
        {
            // The same asset with the same serial is already there: uploading a file twice changes nothing.
            if (byAsset.TryGetValue(r.AssetId, out var serial))
            {
                if (serial != r.Serial) errors.Add(new(r.Line, "asset_conflict", $"Asset {r.AssetId} is already registered with a different serial number."));
            }
            else if (bySerial.TryGetValue(r.Serial, out var asset)) errors.Add(new(r.Line, "serial_conflict", $"Serial {r.Serial} is already registered to asset {asset}."));
            else fresh.Add(r);
        }
        var total = rows.Count;
        if (errors.Count > 0 || req.DryRun)
            return TypedResults.Ok(new ImportDevicesResult(false, total, fresh.Count, total - fresh.Count - errors.Count(e => e.Code is "asset_conflict" or "serial_conflict"),
                errors.OrderBy(e => e.Line).Take(100).ToList()));

        var devices = fresh.Select(r => new Device
        {
            RentfoxxyAssetId = r.AssetId, SerialNumber = r.Serial, Manufacturer = r.Manufacturer, Model = r.Model, BusinessCritical = r.BusinessCritical,
        }).ToList();
        db.Set<Device>().AddRange(devices);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.Of(409, "asset_conflict", "One of these devices was registered at the same moment. Check the file again.");
        }
        // One entry per device, the same as single registration, so a device's own history is complete.
        foreach (var d in devices)
            await audit.AppendAsync(new AuditEntry("device.registered", "device", d.Id.ToString(), After: new JsonObject
            {
                ["rentfoxxy_asset_id"] = d.RentfoxxyAssetId, ["serial_number"] = d.SerialNumber, ["manufacturer"] = d.Manufacturer, ["model"] = d.Model,
                ["business_critical"] = d.BusinessCritical, ["import"] = true,
            }, Reason: req.Reason!.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new ImportDevicesResult(true, total, devices.Count, total - devices.Count, []));
    }

    internal static readonly string[] CheckNames = ["disk_encryption", "antivirus", "firewall", "secure_boot", "windows_supported", "recent_update"];

    /// <summary>true = passing, false = failing, null = not reported or not readable. Never guesses.</summary>
    internal static bool?[] Checks(JsonNode? inventory, string? osBuild, OsSupportOptions os, DateTimeOffset now)
    {
        static bool? OnOff(JsonNode? n) => n?.GetValue<string>() switch { "on" => true, "off" => false, _ => null };
        var posture = inventory?["posture"];
        var volumes = (inventory?["bitlocker_volumes"] as JsonArray)?.Select(v => OnOff(v?["protection"])).ToList() ?? [];
        return
        [
            volumes.Contains(false) ? false : volumes.Count == 0 || volumes.Contains(null) ? null : true,
            OnOff(posture?["defender_realtime"]),
            OnOff(posture?["firewall"]),
            inventory?["secure_boot"]?.GetValue<string>() switch { "enabled" => true, "disabled" or "unsupported" => false, _ => null },
            osBuild is null ? null : os.IsSupported(osBuild),
            posture?["last_update_installed_at"]?.GetValue<string>() is { } at && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, out var t)
                ? now - t <= TimeSpan.FromDays(45) : null,
        ];
    }

    private static string Overall(bool?[] checks) => checks.Contains(false) ? "needs_attention" : checks.Contains(null) ? "unknown" : "compliant";

    private static async Task<IResult> Compliance(RdcDbContext db, ITelemetryQuery telemetry, IOptions<OsSupportOptions> os, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ids = await db.Set<Device>().Where(d => d.CurrentEnrollmentId != null && d.LifecycleState != LifecycleState.Decommissioned).Select(d => d.Id).ToListAsync(ct);
        var all = new List<bool?[]>(ids.Count);
        foreach (var chunk in ids.Chunk(1000))
        {
            var inv = await telemetry.LatestInventoriesAsync(chunk, ct);
            var hb = await telemetry.LatestHeartbeatsAsync(chunk, ct);
            all.AddRange(chunk.Select(id => Checks(inv.GetValueOrDefault(id), hb.GetValueOrDefault(id)?.OsBuild, os.Value, now)));
        }
        var overall = all.Select(Overall).CountBy(x => x).ToDictionary(x => x.Key, x => x.Value);
        return TypedResults.Ok(new ComplianceDto(all.Count, overall.GetValueOrDefault("compliant"), overall.GetValueOrDefault("needs_attention"), overall.GetValueOrDefault("unknown"),
            CheckNames.Select((n, i) => new ComplianceCheckDto(n, all.Count(c => c[i] == true), all.Count(c => c[i] == false), all.Count(c => c[i] is null))).ToList(), now));
    }

    private static async Task<IResult> Export(RdcDbContext db, ITelemetryQuery telemetry, ISecurityEvents security, ICustomerDirectory customers, IAuditLog audit,
        IOptions<OsSupportOptions> os, TimeProvider clock, CancellationToken ct, [FromQuery(Name = "reason")] string? reason = null)
    {
        if ((reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        var now = clock.GetUtcNow();
        var devices = await db.Set<Device>().AsNoTracking().OrderBy(d => d.RentfoxxyAssetId).Take(MaxExportRows + 1).ToListAsync(ct);
        if (devices.Count > MaxExportRows) return Problems.Of(413, "export_too_large", $"At most {MaxExportRows} devices per export.");
        var contracts = await db.Set<Assignment>().AsNoTracking().Where(a => a.Status == AssignmentStatus.Active).ToDictionaryAsync(a => a.DeviceId, a => a.ContractId, ct);
        var terms = new Dictionary<Guid, ContractTerms?>();
        foreach (var k in contracts.Values.Distinct()) terms[k] = await customers.GetContractAsync(k, ct); // ponytail: one query per contract; batch it past a few thousand contracts

        var sb = new StringBuilder("asset_id,serial_number,manufacturer,model,stage,presence,last_seen_at,customer,contract,business_critical,agent_version,os_edition,os_build,")
            .AppendJoin(',', CheckNames).Append(",security_state,last_update_installed_at,open_alerts,registered_at\n");
        foreach (var chunk in devices.Chunk(1000))
        {
            var ids = chunk.Select(d => d.Id).ToList();
            var inv = await telemetry.LatestInventoriesAsync(ids, ct);
            var hb = await telemetry.LatestHeartbeatsAsync(ids, ct);
            var alerts = await security.OpenCountsAsync(ids, ct);
            foreach (var d in chunk)
            {
                var h = hb.GetValueOrDefault(d.Id);
                var i = inv.GetValueOrDefault(d.Id);
                var t = contracts.TryGetValue(d.Id, out var k) ? terms[k] : null;
                var checks = Checks(i, h?.OsBuild, os.Value, now);
                object?[] cells =
                [
                    d.RentfoxxyAssetId, d.SerialNumber, d.Manufacturer, d.Model, Snake.ToSnake(d.LifecycleState.ToString()), Snake.ToSnake(d.Presence.ToString()), d.LastSeenAt,
                    t?.CustomerName, t?.ErpContractId, d.BusinessCritical ? "yes" : "no", h?.AgentVersion, h?.OsEdition, h?.OsBuild,
                    .. checks.Select(c => c switch { true => "pass", false => "fail", null => "unknown" }), Overall(checks),
                    i?["posture"]?["last_update_installed_at"]?.GetValue<string>(), alerts.GetValueOrDefault(d.Id), d.CreatedAt,
                ];
                sb.AppendJoin(',', cells.Select(CsvCell.Of)).Append('\n');
            }
        }
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await audit.AppendAsync(new AuditEntry("fleet.exported", "devices", null,
            After: new JsonObject { ["rows"] = devices.Count, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)) }, Reason: reason!.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.File(bytes, "text/csv", $"devisafe-devices-{now:yyyyMMdd-HHmmss}.csv");
    }
}
