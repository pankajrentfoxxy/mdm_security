using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Rdc.Platform.Db;

/// <summary>
/// Marks the few platform-level tables (tenants, identity providers). Every other entity is tenant-owned by
/// convention: it gets a <c>tenant_id</c> column, the EF tenant filter and a PostgreSQL RLS policy (ADR-0015).
/// Fail closed: forgetting this marker makes a table tenant-scoped, never global.
/// </summary>
public interface IPlatformEntity;

/// <summary>
/// The tenant the current request or job acts in. It comes only from the authenticated principal: the token (users),
/// the device certificate (agents), the enrollment token, or the ERP credential. Never from a body or URL field.
/// </summary>
public sealed class TenantContext
{
    /// <summary>The operator's own tenant. Owns platform users only, never devices.</summary>
    public static readonly Guid PlatformTenantId = Guid.Parse("00000000-0000-4000-8000-000000000001");
    /// <summary>RentFoxxy, tenant #1: every row that existed before multi-tenancy was back-filled to it.</summary>
    public static readonly Guid RentFoxxyTenantId = Guid.Parse("0194f3a2-7c1e-7b4d-9a61-5e2f8c0d1b01");

    public Guid? TenantId { get; private set; }

    /// <summary>Set once per request/scope. Changing it to another tenant is a bug, so it throws.</summary>
    public void Set(Guid tenantId)
    {
        if (TenantId is { } current && current != tenantId)
            throw new InvalidOperationException("The tenant of this scope is already set to a different tenant.");
        TenantId = tenantId;
    }

    public Guid Required => TenantId ?? throw new InvalidOperationException("No tenant context: this operation must run inside a tenant.");
}

/// <summary>
/// Second enforcement layer: sets <c>rdc.tenant_id</c> on the connection before every command, so PostgreSQL row-level
/// security (FORCE, app role without BYPASSRLS) sees the same tenant as the EF filter. With no tenant the setting is empty
/// and every tenant table returns zero rows. Raw SQL is covered too.
/// </summary>
public sealed class TenantConnectionInterceptor(TenantContext tenant) : DbCommandInterceptor, IDbConnectionInterceptor, IDbTransactionInterceptor
{
    private string? _applied;
    private int _appliedOnBackend; // PostgreSQL backend PID the setting was made on: a different physical connection needs it again

    private string Wanted => tenant.TenantId?.ToString() ?? "";

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Apply(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(command, cancellationToken);
        return result;
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Apply(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(command, cancellationToken);
        return result;
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Apply(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(command, cancellationToken);
        return result;
    }

    // A pooled physical connection may carry another scope's setting: force a fresh apply on every open.
    public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => _applied = null;

    public Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        _applied = null;
        return Task.CompletedTask;
    }

    // A session setting made inside a transaction (or after a savepoint) is undone by its rollback: re-apply next time.
    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => _applied = null;

    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        _applied = null;
        return Task.CompletedTask;
    }

    public void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData) => _applied = null;

    public Task RolledBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
    {
        _applied = null;
        return Task.CompletedTask;
    }

    private static int Backend(DbCommand command) => (command.Connection as Npgsql.NpgsqlConnection)?.ProcessID ?? 0;

    private bool Current(DbCommand command) => _applied == Wanted && _appliedOnBackend == Backend(command) && _appliedOnBackend != 0;

    private void Apply(DbCommand command)
    {
        if (Current(command)) return;
        using var set = SetCommand(command);
        set.ExecuteNonQuery();
        (_applied, _appliedOnBackend) = (Wanted, Backend(command));
    }

    private async Task ApplyAsync(DbCommand command, CancellationToken ct)
    {
        if (Current(command)) return;
        await using var set = SetCommand(command);
        await set.ExecuteNonQueryAsync(ct);
        (_applied, _appliedOnBackend) = (Wanted, Backend(command));
    }

    private DbCommand SetCommand(DbCommand command)
    {
        var set = command.Connection!.CreateCommand();
        set.Transaction = command.Transaction;
        set.CommandText = "SELECT set_config('rdc.tenant_id', @rdc_tenant, false)";
        var p = set.CreateParameter();
        p.ParameterName = "rdc_tenant";
        p.Value = Wanted;
        set.Parameters.Add(p);
        return set;
    }
}

/// <summary>Background jobs run once per tenant, each in its own scope with that tenant set (RLS has no "all tenants" mode).</summary>
public static class TenantScopes
{
    public static async Task<IReadOnlyList<Guid>> ActiveTenantIdsAsync(IServiceScopeFactory scopes, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        // tenants is a platform table (no RLS). Exited tenants keep no managed devices.
        return await db.Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM tenants WHERE status <> 'exited' ORDER BY id").ToListAsync(ct);
    }

    public static async Task ForEachTenantAsync(IServiceScopeFactory scopes, Func<IServiceProvider, CancellationToken, Task> work, CancellationToken ct)
    {
        foreach (var id in await ActiveTenantIdsAsync(scopes, ct))
            await InTenantAsync(scopes, id, work, ct);
    }

    /// <param name="actAs">Copied into the new scope so audit rows there name the same person, correlation id and flags.</param>
    public static async Task InTenantAsync(IServiceScopeFactory scopes, Guid tenantId, Func<IServiceProvider, CancellationToken, Task> work, CancellationToken ct,
        ActorContext? actAs = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(tenantId);
        if (actAs is not null) actAs.CopyTo(scope.ServiceProvider.GetRequiredService<ActorContext>());
        await work(scope.ServiceProvider, ct);
    }
}
