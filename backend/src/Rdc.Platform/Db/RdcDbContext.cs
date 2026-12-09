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
public sealed class RdcDbContext(DbContextOptions<RdcDbContext> options, ModelCatalog catalog) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(RdcDbContext).Assembly);
        foreach (var asm in catalog.Assemblies)
            modelBuilder.ApplyConfigurationsFromAssembly(asm);

        // Enums are stored as snake_case text so DB, API and docs share one vocabulary.
        foreach (var prop in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            var t = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            if (t.IsEnum)
                prop.SetValueConverter((ValueConverter)Activator.CreateInstance(typeof(SnakeEnumConverter<>).MakeGenericType(t))!);
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        GuardAppendOnly();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        GuardAppendOnly();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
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
