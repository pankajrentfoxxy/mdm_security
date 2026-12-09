using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Policies;

public sealed class PoliciesModule : IModule
{
    public string Name => "Policies";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<IPolicyQuery, PolicyQuery>(services);

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app) => PolicyEndpoints.Map(app);
}

internal enum PolicyScope { Global, Customer, Device }
internal enum RolloutRing { Canary, Pilot, Broad }
internal enum PolicyStatus { Draft, Published, Retired }

internal sealed class Policy
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    /// <summary>0 while draft. On publish: the next global policy epoch (sequence policy_epoch_seq). Immutable once published.</summary>
    public int Version { get; set; }
    public PolicyScope Scope { get; set; }
    public Guid? ScopeTargetId { get; set; }
    /// <summary>JSON validated against the policy settings schema (heartbeat interval, templates allowed, lock allowed).</summary>
    public required string Settings { get; set; }
    public RolloutRing RolloutRing { get; set; } = RolloutRing.Canary;
    public PolicyStatus Status { get; set; } = PolicyStatus.Draft;
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? PublishedBy { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    /// <summary>Epoch at which this policy stopped applying (retired, or superseded by a newer publish for the same scope).</summary>
    public int? RetiredEpoch { get; set; }
    public DateTimeOffset? RetiredAt { get; set; }
}

internal sealed class PolicyConfig : IEntityTypeConfiguration<Policy>
{
    public void Configure(EntityTypeBuilder<Policy> b)
    {
        b.ToTable("policies", t => t.HasCheckConstraint("ck_policies_publisher_not_author", "published_by IS NULL OR published_by <> created_by"));
        b.Property(x => x.Settings).HasColumnType("jsonb");
        b.HasIndex(x => new { x.Name, x.Version }).IsUnique().HasFilter("version > 0");
        b.HasIndex(x => new { x.Scope, x.ScopeTargetId, x.Status });
    }
}
