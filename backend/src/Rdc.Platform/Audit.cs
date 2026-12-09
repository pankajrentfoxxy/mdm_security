using System.Text.Json.Nodes;
using Rdc.Contracts;

namespace Rdc.Platform;

public enum ActorType { User, System, Agent, Erp }

/// <summary>Who is acting in the current request or job. Filled by the API pipeline; jobs set System.</summary>
public sealed class ActorContext
{
    public ActorType Type { get; set; } = ActorType.System;
    public string Id { get; set; } = "system";
    public Guid? UserId { get; set; }
    public string? Ip { get; set; }
    public Guid CorrelationId { get; set; } = Guid.CreateVersion7();
    public IReadOnlyList<Role> Roles { get; set; } = [];
    public bool BreakGlass { get; set; }
    /// <summary>When the user last authenticated interactively (token auth_time); recorded on approvals as step-up evidence.</summary>
    public DateTimeOffset? AuthTime { get; set; }
    /// <summary>Set when a platform user acts inside a tenant under an approved, time-boxed support grant. Flags every audit row.</summary>
    public Guid? SupportGrantId { get; set; }
    /// <summary>The signed-in user belongs to the platform (operator) tenant.</summary>
    public bool IsPlatformUser { get; set; }

    public void CopyTo(ActorContext other)
    {
        other.Type = Type;
        other.Id = Id;
        other.UserId = UserId;
        other.Ip = Ip;
        other.CorrelationId = CorrelationId;
        other.Roles = Roles;
        other.BreakGlass = BreakGlass;
        other.AuthTime = AuthTime;
        other.SupportGrantId = SupportGrantId;
        other.IsPlatformUser = IsPlatformUser;
    }
}

public sealed record AuditEntry(
    string Action,
    string TargetType,
    string? TargetId,
    JsonNode? Before = null,
    JsonNode? After = null,
    string? Reason = null);

/// <summary>
/// Append-only, hash-chained audit log. AppendAsync must run inside the caller's DB transaction so
/// the audit row commits or rolls back with the change it describes.
/// </summary>
public interface IAuditLog
{
    Task AppendAsync(AuditEntry entry, CancellationToken ct = default);
}
