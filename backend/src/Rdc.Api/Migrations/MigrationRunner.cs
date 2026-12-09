using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Rdc.Platform.Db;

namespace Rdc.Api.Migrations;

// CA2100: SQL here is the EF-generated migration script and table names read from pg_class, never request input.
#pragma warning disable CA2100

public sealed record TableCount(string Table, long Before, long After, long AfterRentFoxxy);

/// <summary>
/// Applies pending migrations as ONE transaction with a row-count report (prompt M1: "back-fill with a dry-run mode and a row-count report").
/// Counts every table before and after; tenant tables are counted under each tenant's RLS scope, so "after" proves every row is visible
/// to a tenant. The transaction commits only if no existing table lost or gained rows. Dry run: same, then always roll back.
/// </summary>
public static class MigrationRunner
{
    public static async Task<IReadOnlyList<TableCount>> RunAsync(string connectionString, ModelCatalog catalog, bool dryRun, TextWriter output)
    {
        var o = new DbContextOptionsBuilder<RdcDbContext>();
        RdcHost.ConfigureDb(o, connectionString);
        await using var db = new RdcDbContext(o.Options, catalog);
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
        if (pending.Count == 0)
        {
            await output.WriteLineAsync("Database is up to date.");
            return [];
        }
        var from = (await db.Database.GetAppliedMigrationsAsync()).LastOrDefault();
        var script = db.GetService<IMigrator>().GenerateScript(from, null, MigrationsSqlGenerationOptions.NoTransactions);

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var before = await CountAsync(conn, tx, null);
        await using (var cmd = new NpgsqlCommand(script, conn, tx) { CommandTimeout = 0 })
            await cmd.ExecuteNonQueryAsync();
        var after = await CountAsync(conn, tx, null);
        var rentfoxxy = await CountAsync(conn, tx, TenantContext.RentFoxxyTenantId);

        var report = after.Keys.Union(before.Keys).Order(StringComparer.Ordinal)
            .Select(t => new TableCount(t, before.GetValueOrDefault(t, -1), after.GetValueOrDefault(t, -1), rentfoxxy.GetValueOrDefault(t, -1))).ToList();
        await output.WriteLineAsync($"Pending: {string.Join(", ", pending)}{(dryRun ? "  (DRY RUN: nothing is kept)" : "")}");
        await output.WriteLineAsync($"{"table",-34}{"before",10}{"after",10}{"rentfoxxy",11}  check");
        var bad = new List<string>();
        foreach (var r in report)
        {
            var check = r.Before < 0 ? "new" : r.After == r.Before ? "ok" : "MISMATCH";
            if (check == "MISMATCH") bad.Add(r.Table);
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{r.Table,-34}{(r.Before < 0 ? "-" : r.Before.ToString(CultureInfo.InvariantCulture)),10}{r.After,10}{(r.AfterRentFoxxy < 0 ? "-" : r.AfterRentFoxxy.ToString(CultureInfo.InvariantCulture)),11}  {check}"));
        }

        if (dryRun || bad.Count > 0)
        {
            await tx.RollbackAsync();
            if (bad.Count > 0) throw new InvalidOperationException($"Row counts changed in {string.Join(", ", bad)}; nothing was applied.");
            await output.WriteLineAsync("Dry run rolled back.");
            return report;
        }
        await tx.CommitAsync();
        await output.WriteLineAsync($"Applied {pending.Count} migration(s).");
        return report;
    }

    /// <param name="onlyTenant">Count only this tenant's rows in RLS tables (null = sum over all tenants).</param>
    private static async Task<Dictionary<string, long>> CountAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid? onlyTenant)
    {
        var tables = new List<(string Name, bool Rls)>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT c.relname, c.relrowsecurity FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p') AND NOT c.relispartition AND c.relname <> '__EFMigrationsHistory'
            ORDER BY c.relname
            """, conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) tables.Add((r.GetString(0), r.GetBoolean(1)));

        var tenants = new List<Guid>();
        if (tables.Any(t => t.Name == "tenants"))
        {
            await using var cmd = new NpgsqlCommand("SELECT id FROM tenants", conn, tx);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) tenants.Add(r.GetGuid(0));
        }

        var counts = new Dictionary<string, long>();
        foreach (var (name, rls) in tables)
        {
            if (!rls)
            {
                if (onlyTenant is null) counts[name] = await ScalarAsync(conn, tx, $"SELECT count(*) FROM \"{name}\"");
                continue;
            }
            long sum = 0;
            foreach (var t in onlyTenant is { } one ? [one] : tenants)
            {
                await using (var set = new NpgsqlCommand("SELECT set_config('rdc.tenant_id', @t, true)", conn, tx))
                {
                    set.Parameters.AddWithValue("t", t.ToString());
                    await set.ExecuteNonQueryAsync();
                }
                sum += await ScalarAsync(conn, tx, $"SELECT count(*) FROM \"{name}\"");
            }
            counts[name] = sum;
        }
        await using (var reset = new NpgsqlCommand("SELECT set_config('rdc.tenant_id', '', true)", conn, tx)) await reset.ExecuteNonQueryAsync();
        return counts;
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
