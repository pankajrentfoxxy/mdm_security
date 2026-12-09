using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.IntegrationTests;

public class AuditImmutabilityTests(RdcFixture f)
{
    private static readonly string[] AppendOnlyTables = ["audit_events", "command_transitions", "approvals", "recovery_case_notes"];

    private async Task WriteSomeAuditAsync()
    {
        await using var scope = f.TenantScope();
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        await scope.ServiceProvider.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry("test.event", "test", Guid.NewGuid().ToString(),
            After: System.Text.Json.Nodes.JsonNode.Parse("""{"k":"v"}""")));
        await tx.CommitAsync();
    }

    private static async Task<PostgresException> SqlFails(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
    }

    [Theory]
    [InlineData("UPDATE {0} SET id = id")]
    [InlineData("DELETE FROM {0}")]
    [InlineData("TRUNCATE {0}")]
    public async Task App_role_has_no_update_delete_or_truncate_rights(string template)
    {
        await WriteSomeAuditAsync();
        foreach (var t in AppendOnlyTables)
        {
            var e = await SqlFails(f.AppCs, string.Format(System.Globalization.CultureInfo.InvariantCulture, template, t));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState);
        }
    }

    [Theory]
    [InlineData("UPDATE audit_events SET reason = 'tampered'")]
    [InlineData("DELETE FROM audit_events")]
    [InlineData("TRUNCATE audit_events")]
    public async Task Even_the_schema_owner_is_stopped_by_the_trigger(string sql)
    {
        await WriteSomeAuditAsync();
        var e = await SqlFails(f.OwnerTenantCs, sql);
        Assert.Contains("append-only", e.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ef_refuses_to_modify_append_only_entities()
    {
        await WriteSomeAuditAsync();
        await using var scope = f.TenantScope();
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        var entityType = db.Model.GetEntityTypes().Single(t => t.GetTableName() == "audit_events").ClrType;
        var row = await ((IQueryable<object>)typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!
            .MakeGenericMethod(entityType).Invoke(db, null)!).FirstAsync();
        db.Entry(row).Property("Reason").CurrentValue = "tampered";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.Entry(row).State = EntityState.Deleted;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Audit_append_outside_a_transaction_is_refused()
    {
        await using var scope = f.TenantScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry("x", "y", null)));
    }

    /// <summary>
    /// Self-contained: it tampers with a row as superuser (bypassing the trigger),
    /// checks the verifier catches it, then restores the row so other tests still see a valid chain.
    /// </summary>
    [Fact]
    public async Task Chain_verification_detects_a_tampered_row()
    {
        await WriteSomeAuditAsync();
        await WriteSomeAuditAsync();
        var auditorSub = RdcFixture.NewSub();
        await f.SeedUserAsync(auditorSub, Role.Auditor);
        var client = f.Client(auditorSub);

        var ok = await client.GetFromJsonAsync<JsonElement>("/v1/audit-events/chain-status");
        Assert.True(ok.GetProperty("verified").GetBoolean());

        await using var c = new NpgsqlConnection(f.SuperCs);
        await c.OpenAsync();
        string? originalReason;
        await using (var read = new NpgsqlCommand("SELECT reason FROM audit_events WHERE tenant_id = '0194f3a2-7c1e-7b4d-9a61-5e2f8c0d1b01' ORDER BY seq LIMIT 1", c))
            originalReason = await read.ExecuteScalarAsync() as string;

        await using (var tx = await c.BeginTransactionAsync())
        {
            await using var cmd = new NpgsqlCommand("""
                ALTER TABLE audit_events DISABLE TRIGGER trg_audit_events_append_only;
                UPDATE audit_events SET reason = 'tampered' WHERE seq = (SELECT min(seq) FROM audit_events WHERE tenant_id = '0194f3a2-7c1e-7b4d-9a61-5e2f8c0d1b01') RETURNING seq;
                """, c, tx);
            var tamperedSeq = (long)(await cmd.ExecuteScalarAsync())!;

            // Check through a separate connection would not see uncommitted data, so commit, verify, then repair.
            await tx.CommitAsync();
            var broken = await client.GetFromJsonAsync<JsonElement>("/v1/audit-events/chain-status");
            Assert.False(broken.GetProperty("verified").GetBoolean());
            Assert.Equal(tamperedSeq, broken.GetProperty("first_broken_seq").GetInt64());
            Assert.Equal("hash_mismatch", broken.GetProperty("problem").GetString());
        }

        await using (var repair = new NpgsqlCommand("""
            UPDATE audit_events SET reason = @r WHERE seq = (SELECT min(seq) FROM audit_events WHERE tenant_id = '0194f3a2-7c1e-7b4d-9a61-5e2f8c0d1b01');
            ALTER TABLE audit_events ENABLE TRIGGER trg_audit_events_append_only;
            """, c))
        {
            repair.Parameters.AddWithValue("r", (object?)originalReason ?? DBNull.Value);
            await repair.ExecuteNonQueryAsync();
        }

        var repaired = await client.GetFromJsonAsync<JsonElement>("/v1/audit-events/chain-status");
        Assert.True(repaired.GetProperty("verified").GetBoolean());
    }

    [Fact]
    public async Task Self_approval_is_rejected_by_the_database()
    {
        var requester = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        await using var c = new NpgsqlConnection(f.AppTenantCs);
        await c.OpenAsync();
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO commands (id, tenant_id, correlation_id, device_id, type, payload, reason, requested_by, sensitivity, state, nonce, expires_at, created_at)
            VALUES (@id, current_setting('rdc.tenant_id')::uuid, @id, @id, 'session_lock', '{}', 'integration test reason', @req, 'sensitive', 'awaiting_approval', @nonce, now() + interval '1 day', now())
            """, c))
        {
            cmd.Parameters.AddWithValue("id", commandId);
            cmd.Parameters.AddWithValue("req", requester);
            cmd.Parameters.AddWithValue("nonce", Guid.NewGuid().ToString());
            await cmd.ExecuteNonQueryAsync();
        }

        await using var approve = new NpgsqlCommand("""
            INSERT INTO approvals (id, tenant_id, command_id, approver_id, decision, step_up_auth_at, decided_at)
            VALUES (gen_random_uuid(), current_setting('rdc.tenant_id')::uuid, @cmd, @req, 'approved', now(), now())
            """, c);
        approve.Parameters.AddWithValue("cmd", commandId);
        approve.Parameters.AddWithValue("req", requester);
        var e = await Assert.ThrowsAsync<PostgresException>(() => approve.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, e.SqlState);
        Assert.Contains("self_approval", e.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Terminal_commands_never_change_and_commands_are_never_deleted()
    {
        var id = Guid.NewGuid();
        await using var c = new NpgsqlConnection(f.OwnerTenantCs);
        await c.OpenAsync();
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO commands (id, tenant_id, correlation_id, device_id, type, payload, reason, requested_by, sensitivity, state, nonce, expires_at, created_at)
            VALUES (@id, current_setting('rdc.tenant_id')::uuid, @id, @id, 'refresh_inventory', '{}', 'integration test reason', @id, 'standard', 'executed', @id::text, now(), now())
            """, c))
        {
            cmd.Parameters.AddWithValue("id", id);
            await cmd.ExecuteNonQueryAsync();
        }
        var e = await SqlFails(f.OwnerTenantCs, $"UPDATE commands SET state = 'queued' WHERE id = '{id}'");
        Assert.Contains("terminal", e.MessageText, StringComparison.Ordinal);
        e = await SqlFails(f.OwnerTenantCs, $"DELETE FROM commands WHERE id = '{id}'");
        Assert.Contains("never deleted", e.MessageText, StringComparison.Ordinal);
    }
}
