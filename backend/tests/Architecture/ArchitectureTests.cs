using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Rdc.Platform.Db;

namespace Rdc.ArchitectureTests;

public partial class ArchitectureTests
{
    private static readonly Assembly[] Modules = RdcHost.Modules.Select(m => m.GetType().Assembly).ToArray();
    private static readonly string[] AuditTables = ["audit_events", "command_transitions", "approvals", "recovery_case_notes", "lock_kill_switch"];
    private static readonly string[] AuditEntities = ["AuditEvent", "CommandTransition", "Approval", "RecoveryCaseNote"];

    private static readonly Regex EfMutation = new(
        $@"Set<({string.Join('|', AuditEntities)})>\(\)[^;]*\.(ExecuteUpdate|ExecuteDelete|RemoveRange|Remove|UpdateRange|Update)\w*\(",
        RegexOptions.Singleline);

    private static readonly Regex SqlMutation = new(
        $@"\b(UPDATE|DELETE\s+FROM|TRUNCATE)\s+""?({string.Join('|', AuditTables)})\b", RegexOptions.IgnoreCase);

    [Fact]
    public void Modules_never_reference_each_other()
    {
        var names = Modules.Select(a => a.GetName().Name!).ToHashSet();
        foreach (var m in Modules)
        {
            var bad = m.GetReferencedAssemblies().Select(r => r.Name!).Where(names.Contains).ToList();
            Assert.True(bad.Count == 0, $"{m.GetName().Name} references {string.Join(", ", bad)}; use Rdc.Platform interfaces or events.");
        }
    }

    [Fact]
    public void Module_entities_are_internal_so_no_other_module_can_query_their_tables()
    {
        foreach (var m in Modules)
        foreach (var cfg in m.GetTypes().Where(t => !t.IsAbstract))
        foreach (var i in cfg.GetInterfaces().Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEntityTypeConfiguration<>)))
        {
            var entity = i.GetGenericArguments()[0];
            Assert.False(entity.IsPublic, $"{entity.FullName} is public; module entities must be internal.");
        }
    }

    [Fact]
    public void Every_append_only_entity_is_protected_by_a_db_trigger_and_vice_versa()
    {
        using var db = new DesignTimeFactory().CreateDbContext([]);
        var appendOnlyTables = db.Model.GetEntityTypes()
            .Where(t => typeof(IAppendOnly).IsAssignableFrom(t.ClrType)).Select(t => t.GetTableName()!).Order().ToList();
        Assert.Equal(AuditTables.Order(), appendOnlyTables);
        foreach (var t in AuditTables)
            Assert.Contains($"'{t}'", Rdc.Api.Migrations.DbProtections.Up + Rdc.Api.Migrations.DbProtections.M3AppendOnly, StringComparison.Ordinal);
    }

    /// <summary>
    /// Build-breaking scan: no code path may issue UPDATE or DELETE against audit tables. Migrations are excluded
    /// (they are reviewed DDL); DbProtections only defines the triggers that forbid it.
    /// </summary>
    [Fact]
    public void No_code_updates_or_deletes_audit_tables()
    {
        var root = RepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "backend", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var hits = files.SelectMany(f =>
        {
            var text = File.ReadAllText(f);
            return EfMutation.Matches(text).Concat(SqlMutation.Matches(text)).Select(m => $"{Path.GetRelativePath(root, f)}: {m.Value}");
        }).ToList();
        Assert.True(hits.Count == 0, "Audit tables are append-only:\n" + string.Join('\n', hits));
    }

    [Fact]
    public void The_scan_itself_catches_violations()
    {
        Assert.Matches(SqlMutation, "await db.Database.ExecuteSqlRawAsync(\"delete from audit_events where 1=1\")");
        Assert.Matches(SqlMutation, "UPDATE command_transitions SET to_state = 'x'");
        Assert.Matches(EfMutation, "db.Set<AuditEvent>().Where(x => true).ExecuteDeleteAsync();");
        Assert.Matches(EfMutation, "db.Set<Approval>().Remove(a);");
        Assert.DoesNotMatch(EfMutation, "db.Set<AuditEvent>().Add(e);");
    }

    /// <summary>ADR-0026: one place on the laptop can start a Windows reset, and the simulator and dev tools are not it.</summary>
    [Fact]
    public void Only_one_file_can_erase_a_laptop()
    {
        var root = RepoRoot();
        var hits = new[] { "agent", "backend", "simulator" }.SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, d), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.EndsWith("ArchitectureTests.cs", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains("MDM_RemoteWipe", StringComparison.Ordinal)).Select(Path.GetFileName).ToList();
        Assert.Equal(["WindowsReset.cs"], hits);
    }

    /// <summary>M1 (ADR-0015): nothing may switch the tenant filter off. The operator's cross-tenant reads go through audited SQL functions.</summary>
    [Fact]
    public void No_query_bypasses_the_tenant_filter()
    {
        var root = RepoRoot();
        var hits = Directory.EnumerateFiles(Path.Combine(root, "backend", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains("IgnoreQueryFilters", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(root, f)).ToList();
        Assert.True(hits.Count == 0, "Tenant filter bypassed in:\n" + string.Join('\n', hits));
    }

    /// <summary>Every table is tenant-owned (filter + RLS) unless it is one of the reviewed platform tables; the RLS list matches the model.</summary>
    [Fact]
    public void Every_table_is_tenant_scoped_or_a_reviewed_platform_table()
    {
        using var db = new DesignTimeFactory().CreateDbContext([]);
        var types = db.Model.GetEntityTypes().ToList();
        var platform = types.Where(t => !Rdc.Platform.Db.RdcDbContext.IsTenantOwned(t)).Select(t => t.GetTableName()).Order().ToList();
        Assert.Equal(["agent_releases", "identity_providers", "lock_kill_switch", "support_grants", "tenants"], platform);
        var tenantTables = types.Where(Rdc.Platform.Db.RdcDbContext.IsTenantOwned).Select(t => t.GetTableName()!).Order().ToList();
        Assert.Equal(tenantTables, Rdc.Api.Migrations.TenancyProtections.TenantTables.Order().ToList());
        // Unique indexes are per tenant and foreign keys between tenant tables include tenant_id.
        foreach (var t in types.Where(Rdc.Platform.Db.RdcDbContext.IsTenantOwned))
        {
            Assert.All(t.GetIndexes(), i => Assert.Equal("TenantId", i.Properties[0].Name));
            Assert.All(t.GetForeignKeys().Where(f => Rdc.Platform.Db.RdcDbContext.IsTenantOwned(f.PrincipalEntityType)),
                f => Assert.Contains(f.Properties, p => p.Name == "TenantId"));
        }
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Rdc.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
