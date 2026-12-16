using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

namespace Rdc.Platform;

// Cross-module contracts. Modules never reference each other (ADR-0001); one module implements a port,
// others consume it. Values are plain strings/records so no entity type leaks across modules.

public sealed record DeviceRef(Guid Id, string AssetId, string SerialNumber, string Manufacturer, string Model, string LifecycleState, Guid? CurrentEnrollmentId,
    bool BusinessCritical = false, string Presence = "never_seen", DateTimeOffset? LastSeenAt = null, Guid? ActiveContractId = null);

public sealed record HardwareInfo(string Manufacturer, string Model, string? TpmVersion, string? BiosVendor);

/// <summary>Implemented by Devices.</summary>
public interface IDeviceRegistry
{
    Task<DeviceRef?> FindAsync(Guid deviceId, CancellationToken ct = default);
    /// <summary>Asset ids for display in lists (one query). Ids not in this tenant are absent.</summary>
    Task<IReadOnlyDictionary<Guid, string>> AssetIdsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);
    /// <summary>Moves lifecycle only if the device is currently in one of <paramref name="from"/>. Returns false otherwise.</summary>
    Task<bool> TransitionAsync(Guid deviceId, IReadOnlyCollection<string> from, string to, CancellationToken ct = default);
    Task SetCurrentEnrollmentAsync(Guid deviceId, Guid? enrollmentId, CancellationToken ct = default);
    /// <param name="health">healthy, degraded or unhealthy, as reported by the agent.</param>
    Task RecordSeenAsync(Guid deviceId, DateTimeOffset at, string health, CancellationToken ct = default);
    Task RecordHardwareAsync(Guid deviceId, HardwareInfo hw, CancellationToken ct = default);
}

public sealed record DeviceIdentity(Guid DeviceId, Guid EnrollmentId, string CertThumbprint, Guid TenantId);

public sealed record EnrollmentSummary(Guid EnrollmentId, string Status, string KeyProtection, string CertThumbprint, DateTimeOffset CertNotAfter,
    string AgentVersion, DateTimeOffset EnrolledAt);

/// <summary>Implemented by Enrollment.</summary>
public interface IDeviceIdentityService
{
    /// <summary>Active enrollment for a client certificate that chains to the RDC device CA and is in validity; else null with a reason.</summary>
    Task<(DeviceIdentity? Identity, string? Reason)> ResolveAsync(X509Certificate2 cert, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, EnrollmentSummary>> GetCurrentAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);
    /// <summary>Revokes the device's active enrollment: its certificate is refused from the next request. Returns the revoked enrollment id.</summary>
    Task<Guid?> RevokeAsync(Guid deviceId, string reason, CancellationToken ct = default);
}

public sealed record HeartbeatSummary(DateTimeOffset ReceivedAt, string AgentVersion, string OsEdition, string OsBuild, long UptimeS,
    string Power, int? BatteryPercent, string Network, string ServiceHealth, int? PolicyVersionApplied);

public sealed record HeartbeatBucket(DateTimeOffset Hour, int Received);

/// <summary>Implemented by Telemetry.</summary>
public interface ITelemetryQuery
{
    Task<IReadOnlyDictionary<Guid, HeartbeatSummary>> LatestHeartbeatsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);
    Task<(DateTimeOffset CapturedAt, JsonNode Payload)?> LatestInventoryAsync(Guid deviceId, CancellationToken ct = default);
    /// <summary>Latest inventory payload per device (one query); devices that never reported are absent.</summary>
    Task<IReadOnlyDictionary<Guid, JsonNode>> LatestInventoriesAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);
    Task<IReadOnlyList<HeartbeatBucket>> HourlyBucketsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
    /// <summary>Devices whose latest heartbeat (last 35 days) reports policy_version_applied ≥ <paramref name="epoch"/>.</summary>
    Task<int> CountOnPolicyAsync(int epoch, CancellationToken ct = default);
}

/// <summary>Implemented by Telemetry (ADR-0025).</summary>
public interface ISoftwareInventory
{
    /// <summary>Deletes every stored software row of this tenant: switching the setting off also removes what it collected. Returns how many.</summary>
    Task<int> DeleteAllAsync(CancellationToken ct = default);
}

/// <summary>Implemented by Security. Raising an event never triggers a command (no punitive automation).</summary>
public interface ISecurityEvents
{
    /// <param name="type">snake_case SecurityEvent type, e.g. "unenrolled_telemetry".</param>
    Task RaiseAsync(string type, string severity, Guid? deviceId, JsonObject details, bool? signatureValid = null, CancellationToken ct = default);
    /// <param name="deviceId">null = whole fleet.</param>
    Task<int> CountOpenAsync(Guid? deviceId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, int>> OpenCountsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);
    /// <summary>
    /// Raises the alert with its catalogue severity unless one of the same type, device and <paramref name="dedupeKey"/> is still open
    /// (or was raised within <paramref name="window"/>). Returns whether it was raised. Never queues a command.
    /// </summary>
    Task<bool> RaiseOnceAsync(string type, Guid? deviceId, JsonObject details, string dedupeKey, TimeSpan? window = null, CancellationToken ct = default);
}

/// <summary>Contract + customer terms as RDC knows them (mirrored from the CRM; manual entry until Phase 3). Implemented by Erp.</summary>
public sealed record ContractTerms(Guid ContractId, string ErpContractId, string Status, Guid CustomerId, string CustomerName,
    bool LockAllowed, bool NoticesAllowed, bool ManagementDisclosed, string ManagementModel, string? SupportContact);

public interface ICustomerDirectory
{
    Task<ContractTerms?> GetContractAsync(Guid contractId, CancellationToken ct = default);
    /// <summary>Contracts whose CRM overdue case is open (reference only, for the Recovery tile).</summary>
    Task<int> CountOpenOverdueAsync(CancellationToken ct = default);
}

/// <summary>
/// Effective policy for a device. <see cref="Epoch"/> is a global counter bumped by every publish or retire, so it only ever
/// increases; agents refuse commands signed with an epoch older than the one they applied. Implemented by Policies.
/// </summary>
public sealed record EffectivePolicy(int Epoch, int? HeartbeatIntervalSeconds, bool LockAllowed, IReadOnlyList<Guid> PolicyIds);

public interface IPolicyQuery
{
    Task<int> CurrentEpochAsync(CancellationToken ct = default);
    Task<EffectivePolicy> EffectiveAsync(Guid deviceId, Guid? customerId, CancellationToken ct = default);
}

public sealed record CommandStats(int Total, int Failed, double? ReceiptP50Seconds, double? ReceiptP95Seconds);

/// <summary>Implemented by Commands.</summary>
/// <summary>Implemented by Commands (ADR-0022): the latest signed Vendor Lock kill-switch statement.</summary>
public interface ILockControl
{
    Task<System.Text.Json.Nodes.JsonObject?> CurrentStatementAsync(CancellationToken ct = default);
}

public interface ICommandQueue
{
    /// <summary>A validly signed agent event about Vendor Lock (applied, code used). Runs in its own transaction.</summary>
    Task OnLockEventAsync(Guid deviceId, string type, Guid? lockId, string? reason, DateTimeOffset at, CancellationToken ct = default);
    Task<bool> HasPendingAsync(Guid deviceId, CancellationToken ct = default);
    Task<CommandStats> StatsAsync(DateTimeOffset since, CancellationToken ct = default);
    /// <summary>The agent refused a command it received (signed security event). Fails it so it is not redelivered forever.</summary>
    Task FailFromAgentRejectionAsync(Guid deviceId, Guid commandId, string rejectionType, CancellationToken ct = default);
    /// <summary>Cancels every command of the device that has not been receipted yet (lifecycle: reimage, decommission). Returns how many.</summary>
    Task<int> CancelOpenAsync(Guid deviceId, string reason, CancellationToken ct = default);
    /// <summary>Latest QC test notice per device: its command state and when it was requested.</summary>
    Task<IReadOnlyDictionary<Guid, (string State, DateTimeOffset RequestedAt)>> QcNoticesAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);
}

public sealed record ApprovalRecord(Guid ApproverId, bool Approved, string? Comment, DateTimeOffset StepUpAuthAt, DateTimeOffset DecidedAt);

/// <summary>Implemented by Approvals. Runs inside the caller's transaction; the DB refuses self-approval (rdc_approvals_no_self_approval).</summary>
public interface IApprovalStore
{
    /// <returns>false if this approver already decided on this command.</returns>
    Task<bool> TryRecordAsync(Guid commandId, Guid approverId, bool approved, string? comment, DateTimeOffset stepUpAuthAt, CancellationToken ct = default);
    Task<IReadOnlyList<ApprovalRecord>> ListAsync(Guid commandId, CancellationToken ct = default);
}

/// <summary>What placeholders may draw on. Filled by the server only; requesters never supply notice text.</summary>
public sealed record NoticeContext(string AssetId, string? CustomerName, string? ErpContractId, string? SupportContact);

public sealed record RenderedNotice(Guid? TemplateId, int TemplateVersion, string Category, string Text, string SupportContact, Guid? ApprovedBy);

public sealed record NoticeRecord(Guid? TemplateId, int TemplateVersion, string Category, string RenderedText, string SupportContact,
    DateTimeOffset? ShownAt, DateTimeOffset? DismissedAt);

/// <summary>Implemented by Notices. Only published (approved) templates render; RecordAsync runs in the caller's transaction.</summary>
public interface INotices
{
    /// <returns>Error code template_not_found / template_not_published when it cannot be sent.</returns>
    Task<(RenderedNotice? Notice, string? Error)> RenderAsync(Guid templateId, NoticeContext ctx, CancellationToken ct = default);
    /// <summary>Fixed, code-reviewed text for the QC "test notice OK" check on devices still in RentFoxxy's hands.</summary>
    RenderedNotice QcTestNotice(NoticeContext ctx);
    Task RecordAsync(Guid commandId, RenderedNotice notice, CancellationToken ct = default);
    Task MarkShownAsync(Guid commandId, DateTimeOffset at, CancellationToken ct = default);
    Task MarkDismissedAsync(Guid commandId, DateTimeOffset at, CancellationToken ct = default);
    Task<NoticeRecord?> GetAsync(Guid commandId, CancellationToken ct = default);
}

/// <summary>
/// Implemented by Erp. Queues an RDC → CRM event in erp_event_outbox on the caller's DbContext, so the caller's
/// SaveChanges persists it in the same transaction as the business change. Types: docs/erp/events.md.
/// </summary>
public interface IErpOutbound
{
    Task EmitAsync(string type, Guid deviceId, JsonObject data, CancellationToken ct = default);
}

public sealed record AssetUpsert(string AssetId, string SerialNumber, string Manufacturer, string Model);

/// <summary>Result of applying a CRM fact. Error null = applied (or already true). Retryable = may succeed once earlier events arrive.</summary>
public sealed record SyncOutcome(string? Error = null, bool Retryable = false, bool Stale = false)
{
    public static readonly SyncOutcome Ok = new();
}

public sealed record AssetState(Guid DeviceId, string AssetId, string SerialNumber, string LifecycleState, Guid? ActiveContractId);

/// <summary>Implemented by Devices: the only device changes the ERP inbox may make (registry facts and assignments; never commands).</summary>
public interface IAssetSync
{
    Task<SyncOutcome> UpsertAsync(AssetUpsert asset, CancellationToken ct = default);
    Task<SyncOutcome> DispatchAsync(string assetId, Guid contractId, Guid customerId, DateTimeOffset at, CancellationToken ct = default);
    Task<SyncOutcome> ReturnAsync(string assetId, DateTimeOffset at, CancellationToken ct = default);
    Task<IReadOnlyList<AssetState>> ListAsync(IReadOnlyCollection<string> assetIds, CancellationToken ct = default);
}

/// <summary>Implemented by Recovery.</summary>
public interface IRecoveryQuery
{
    Task<int> CountOpenAsync(CancellationToken ct = default);
}

/// <summary>The authenticated device for the current agent request (set by the agent auth middleware).</summary>
public sealed class DeviceContext
{
    public DeviceIdentity? Identity { get; set; }
    public X509Certificate2? Certificate { get; set; }
    public DeviceIdentity Required => Identity ?? throw new InvalidOperationException("No authenticated device");
}

/// <summary>Heartbeat and presence settings (A3). Server-configurable; interval clamped to 5–15 minutes.</summary>
public sealed class HeartbeatOptions
{
    public int IntervalSeconds { get; set; } = 600;
    public int JitterPercent { get; set; } = 30;
    public int StaleAfterMissedIntervals { get; set; } = 3;
    public int OfflineAfterHours { get; set; } = 24;

    public int EffectiveIntervalSeconds => Math.Clamp(IntervalSeconds, 300, 900);
    public TimeSpan StaleAfter => TimeSpan.FromSeconds(EffectiveIntervalSeconds * StaleAfterMissedIntervals);
    public TimeSpan OfflineAfter => TimeSpan.FromHours(OfflineAfterHours);
}

/// <summary>A tenant as other modules see it. Implemented by Tenancy.</summary>
public sealed record TenantInfo(Guid Id, string Slug, string DisplayName, string Status, string Plan, bool IsPlatform, int DeviceQuota,
    string? SupportContact, string? DeviceCaCertificatePem, int OfflineAlertDays = 3, string CustomerType = "vendor",
    bool LocationEnabled = false, bool SoftwareInventoryEnabled = false)
{
    public bool IsActive => Status == "active";
}

public sealed record TenantIssuer(Guid TenantId, string Audience);

public interface ITenants
{
    Task<TenantInfo?> GetAsync(Guid tenantId, CancellationToken ct = default);
    Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken ct = default);
    /// <summary>The tenant and audience of a per-tenant SSO issuer (identity_providers); null if the issuer is unknown or disabled.</summary>
    Task<TenantIssuer?> IssuerAsync(string issuer, CancellationToken ct = default);
    /// <summary>Stores the tenant's device CA intermediate certificate (created on first use by Enrollment).</summary>
    Task SetDeviceCaAsync(Guid tenantId, string certificatePem, CancellationToken ct = default);
}

/// <summary>Plans gate features (prompt "Plans"). Track &lt; Protect &lt; Recover.</summary>
public static class Plans
{
    public const string Track = "track", Protect = "protect", Recover = "recover";
    private static readonly string[] Order = [Track, Protect, Recover];

    public static bool Includes(string tenantPlan, string required) =>
        Array.IndexOf(Order, tenantPlan) >= Array.IndexOf(Order, required) && Array.IndexOf(Order, required) >= 0;

    public static bool IsValid(string plan) => Order.Contains(plan);
}
