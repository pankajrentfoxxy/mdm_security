using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Rdc.Platform.Db;

/// <summary>Marker for rows that may only ever be inserted (audit, transitions, approvals, notes).</summary>
public interface IAppendOnly;

/// <summary>Assemblies whose IEntityTypeConfiguration types form the model. Fixed at startup.</summary>
public sealed record ModelCatalog(IReadOnlyList<Assembly> Assemblies);

/// <summary>
/// Single system-of-record context. Each module maps only its own internal entity types, so
/// cross-module table access does not compile. One context keeps one migration history.
/// </summary>
public sealed class RdcDbContext(DbContextOptions<RdcDbContext> options, ModelCatalog catalog, TenantContext? tenant = null) : DbContext(options)
{
    public const string TenantColumn = "TenantId";

    /// <summary>The tenant the EF filter compares with. No tenant = <see cref="Guid.Empty"/>, which matches no row (fail closed).</summary>
    public Guid CurrentTenant => tenant?.TenantId ?? Guid.Empty;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(RdcDbContext).Assembly);
        foreach (var asm in catalog.Assemblies)
            modelBuilder.ApplyConfigurationsFromAssembly(asm);

        // ADR-0015: every entity except IPlatformEntity gets tenant_id (shadow property) and a global tenant filter.
        // PostgreSQL RLS enforces the same rule a second time (TenantConnectionInterceptor + migration policies).
        foreach (var et in modelBuilder.Model.GetEntityTypes().Where(t => !typeof(IPlatformEntity).IsAssignableFrom(t.ClrType) && t.BaseType is null).ToList())
        {
            modelBuilder.Entity(et.ClrType).Property<Guid>(TenantColumn);
            var e = Expression.Parameter(et.ClrType, "e");
            var body = Expression.Equal(
                Expression.Call(typeof(EF), nameof(EF.Property), [typeof(Guid)], e, Expression.Constant(TenantColumn)),
                Expression.Property(Expression.Constant(this), nameof(CurrentTenant)));
            modelBuilder.Entity(et.ClrType).HasQueryFilter(Expression.Lambda(body, e));
        }
        TenantScopeKeys(modelBuilder.Model);

        // Enums are stored as snake_case text so DB, API and docs share one vocabulary.
        foreach (var prop in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            var t = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            if (t.IsEnum)
                prop.SetValueConverter((ValueConverter)Activator.CreateInstance(typeof(SnakeEnumConverter<>).MakeGenericType(t))!);
        }
    }

    public static bool IsTenantOwned(Microsoft.EntityFrameworkCore.Metadata.IReadOnlyEntityType t) => t.FindProperty(TenantColumn) is not null;

    /// <summary>
    /// Indexes lead with tenant_id (unique constraints become per tenant), and a foreign key between two tenant tables becomes
    /// (tenant_id, x) → (tenant_id, id), so a row can never reference another tenant's row (prompt "Isolation rules").
    /// </summary>
    private static void TenantScopeKeys(Microsoft.EntityFrameworkCore.Metadata.IMutableModel model)
    {
        foreach (var et in model.GetEntityTypes().Where(IsTenantOwned).ToList())
        {
            var tid = et.FindProperty(TenantColumn)!;
            foreach (var fk in et.GetForeignKeys().Where(f => IsTenantOwned(f.PrincipalEntityType) && !f.Properties.Contains(tid)).ToList())
            {
                var principal = fk.PrincipalEntityType;
                var key = principal.FindKey([principal.FindProperty(TenantColumn)!, .. fk.PrincipalKey.Properties])
                          ?? principal.AddKey([principal.FindProperty(TenantColumn)!, .. fk.PrincipalKey.Properties]);
                var (props, required, delete) = (fk.Properties.ToList(), fk.IsRequired, fk.DeleteBehavior);
                et.RemoveForeignKey(fk);
                var n = et.AddForeignKey([tid, .. props], key, principal);
                n.IsRequired = required;
                n.DeleteBehavior = delete;
            }
            foreach (var ix in et.GetIndexes().Where(i => i.Properties[0] != tid).ToList())
            {
                var (props, unique, name, annotations) = (ix.Properties.ToList(), ix.IsUnique, ix.GetDatabaseName(),
                    ix.GetAnnotations().Select(a => (a.Name, a.Value)).ToList());
                et.RemoveIndex(ix);
                List<Microsoft.EntityFrameworkCore.Metadata.IMutableProperty> scoped = [tid, .. props.Where(p => p != tid)];
                // Named: two indexes may share columns with different filters. EF drops its own FK index when a named one covers it.
                var n = et.AddIndex(scoped, name ?? $"ix_{et.GetTableName()}_{string.Join('_', scoped.Select(p => p.GetColumnName()))}");
                n.IsUnique = unique;
                foreach (var (an, av) in annotations) n.SetAnnotation(an, av); // filter, nulls-distinct, method...
            }
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        GuardAppendOnly();
        StampTenant();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        GuardAppendOnly();
        StampTenant();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>New rows take the scope's tenant. A row already tagged with another tenant, or a write with no tenant, throws.</summary>
    private void StampTenant()
    {
        foreach (var entry in ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified))
        {
            if (entry.Metadata.FindProperty(TenantColumn) is null) continue;
            var p = entry.Property(TenantColumn);
            var current = tenant?.TenantId ?? throw new InvalidOperationException($"Cannot write {entry.Metadata.ClrType.Name} without a tenant context.");
            if (entry.State == EntityState.Added && (Guid)p.CurrentValue! == Guid.Empty) p.CurrentValue = current;
            else if ((Guid)p.CurrentValue! != current)
                throw new InvalidOperationException($"{entry.Metadata.ClrType.Name} belongs to another tenant; cross-tenant writes are refused.");
        }
    }

    // Third line of defence after DB grants and triggers: the app itself refuses to emit UPDATE/DELETE.
    private void GuardAppendOnly()
    {
        var bad = ChangeTracker.Entries()
            .FirstOrDefault(e => e.Entity is IAppendOnly && e.State is EntityState.Modified or EntityState.Deleted);
        if (bad is not null)
            throw new InvalidOperationException($"{bad.Entity.GetType().Name} is append-only; {bad.State} is not allowed.");
    }
}

public sealed class SnakeEnumConverter<T>() : ValueConverter<T, string>(ToDb, FromDb) where T : struct, Enum
{
    private static readonly Expression<Func<T, string>> ToDb = v => Snake.ToSnake(v.ToString());
    private static readonly Expression<Func<string, T>> FromDb = s => Enum.Parse<T>(Snake.ToPascal(s));
}

public static class Snake
{
    public static string ToSnake(string pascal)
    {
        var sb = new StringBuilder(pascal.Length + 4);
        for (var i = 0; i < pascal.Length; i++)
        {
            var c = pascal[i];
            if (char.IsUpper(c) && i > 0) sb.Append('_');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static string ToKebab(Enum value) => ToSnake(value.ToString()).Replace('_', '-');

    public static string ToPascal(string snake) =>
        string.Concat(snake.Split('_').Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
}
