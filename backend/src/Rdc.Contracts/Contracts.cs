using System.Text.Json.Nodes;

namespace Rdc.Contracts;

public enum Role
{
    Auditor,
    ItSupport,
    Operations,
    Finance,
    SecurityAdmin,
    SecurityApprover,
    PlatformAdmin,
}

/// <summary>Cursor page. next_cursor is null on the last page.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record MeDto(Guid Id, string Email, string DisplayName, IReadOnlyList<Role> Roles, IReadOnlyList<string> Permissions, DateTimeOffset AsOf);

public sealed record RoleAssignmentDto(Guid Id, Role Role, Guid GrantedBy, DateTimeOffset GrantedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt);

public sealed record UserDto(Guid Id, string Email, string DisplayName, string Status, bool IsBreakGlass, DateTimeOffset? LastAuthAt, IReadOnlyList<RoleAssignmentDto> Roles);

public sealed record GrantRoleRequest(Role Role, string Reason, DateTimeOffset? ExpiresAt);

public sealed record RevokeRoleRequest(string Reason);

public sealed record AuditEventDto(
    Guid Id, long Seq, DateTimeOffset OccurredAt, string ActorType, string ActorId, string? ActorIp, string Action,
    string TargetType, string? TargetId, Guid CorrelationId, JsonNode? Before, JsonNode? After, string? Reason,
    bool BreakGlass, string PrevHash, string Hash);

public sealed record ChainStatusDto(bool Verified, long EventCount, long? LastSeq, string? LastHash, long? FirstBrokenSeq, string? Problem, DateTimeOffset VerifiedAt);
