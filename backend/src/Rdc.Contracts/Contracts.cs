using System.Text.Json.Nodes;

namespace Rdc.Contracts;

/// <summary>Tenant roles (granted inside a vendor tenant) and platform roles (operator tenant only). ADR-0017.</summary>
public enum Role
{
    Auditor,
    Technician,
    Operations,
    Finance,
    SecurityAdmin,
    SecurityApprover,
    TenantAdmin,
    TenantOwner,
    Support,
    PlatformOwner,
    PlatformSupport,
    PlatformCompliance,
}

/// <summary>Cursor page. next_cursor is null on the last page.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record MeDto(Guid Id, string Email, string DisplayName, IReadOnlyList<Role> Roles, IReadOnlyList<string> Permissions, DateTimeOffset AsOf,
    MeTenantDto? Tenant = null, Guid? SupportGrantId = null);

/// <summary>The tenant the session acts in. For a platform user under a support grant: the customer tenant.</summary>
public sealed record MeTenantDto(Guid Id, string Slug, string DisplayName, string Plan, string Status, bool IsPlatform, string CustomerType = "vendor");

public sealed record RoleAssignmentDto(Guid Id, Role Role, Guid GrantedBy, DateTimeOffset GrantedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt);

public sealed record UserDto(Guid Id, string Email, string DisplayName, string Status, bool IsBreakGlass, DateTimeOffset? LastAuthAt, IReadOnlyList<RoleAssignmentDto> Roles);

public sealed record GrantRoleRequest(Role Role, string Reason, DateTimeOffset? ExpiresAt);

public sealed record RevokeRoleRequest(string Reason);

public sealed record AuditEventDto(
    Guid Id, long Seq, DateTimeOffset OccurredAt, string ActorType, string ActorId, string? ActorIp, string Action,
    string TargetType, string? TargetId, Guid CorrelationId, JsonNode? Before, JsonNode? After, string? Reason,
    bool BreakGlass, string PrevHash, string Hash);

public sealed record ChainStatusDto(bool Verified, long EventCount, long? LastSeq, string? LastHash, long? FirstBrokenSeq, string? Problem, DateTimeOffset VerifiedAt);

// ---------- Devices (RDC-001) ----------

public sealed record RegisterDeviceRequest(string RentfoxxyAssetId, string SerialNumber, string Manufacturer, string Model, bool BusinessCritical, string? Reason);

public sealed record UpdateDeviceRequest(string? Manufacturer, string? Model, bool? BusinessCritical, string Reason);

public sealed record DeviceListItemDto(
    Guid Id, string RentfoxxyAssetId, string SerialNumber, string Manufacturer, string Model, string LifecycleState,
    string Presence, string Health, DateTimeOffset? LastSeenAt, bool BusinessCritical, bool Enrolled, DateTimeOffset CreatedAt);

public sealed record EnrollmentDto(Guid Id, string Status, string KeyProtection, string CertThumbprint, DateTimeOffset CertNotAfter, string AgentVersion, DateTimeOffset EnrolledAt);

public sealed record HardwareRevisionDto(Guid Id, string Manufacturer, string Model, string? TpmVersion, string? BiosVendor);

public sealed record LatestHeartbeatDto(DateTimeOffset ReceivedAt, string AgentVersion, string OsEdition, string OsBuild, long UptimeS,
    string Power, int? BatteryPercent, string Network, string ServiceHealth, int? PolicyVersionApplied, bool OsSupported);

public sealed record QcStatusDto(bool CertificateOk, bool HeartbeatOk, string TestNotice, DateTimeOffset? SignedOffAt, Guid? SignedOffBy);

public sealed record DeviceDetailDto(
    Guid Id, string RentfoxxyAssetId, string SerialNumber, string Manufacturer, string Model, HardwareRevisionDto? HardwareRevision,
    string LifecycleState, string Presence, string Health, DateTimeOffset? LastSeenAt, bool BusinessCritical, DateTimeOffset CreatedAt,
    EnrollmentDto? Enrollment, LatestHeartbeatDto? LatestHeartbeat, JsonNode? LatestInventory, DateTimeOffset? InventoryCapturedAt,
    int OpenAlerts, QcStatusDto Qc, AssignmentDto? Assignment, DateTimeOffset AsOf);

public sealed record HeartbeatBucketDto(DateTimeOffset Hour, int Received, int Expected);

public sealed record QcSignOffRequest(string Notes);

// ---------- Enrollment (RDC-001/002) ----------

public sealed record EnrollmentTokenDto(Guid Id, Guid DeviceId, string Token, DateTimeOffset ExpiresAt);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record EnrollRequest(string EnrollmentToken, string CsrPem, string SerialNumber, string Manufacturer, string Model,
    string KeyProtection, string AgentVersion);

public sealed record SigningKeyDto(string KeyId, string Algorithm, string PublicKeySpki, DateTimeOffset NotBefore, DateTimeOffset? NotAfter);

public sealed record HeartbeatConfigDto(int IntervalSeconds, int JitterPercent);

public sealed record EnrollResponse(Guid DeviceId, Guid EnrollmentId, string CertificatePem, string CaCertificatePem, DateTimeOffset CertNotAfter,
    IReadOnlyList<SigningKeyDto> CommandSigningKeys, HeartbeatConfigDto Heartbeat, IReadOnlyList<SigningKeyDto>? UpdateSigningKeys = null,
    string? UnlockKey = null);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record RenewCertificateRequest(string CsrPem, string KeyProtection);

// ---------- Telemetry (RDC-003/004) ----------

/// <summary>watchdog_restore: false when the customer's own IT also manages the device (co_managed, customer_mdm): the watchdog then
/// only reports a stopped agent and never restarts it (ADR-0020, M2 decision 1).</summary>
/// <summary>lock_control: the latest platform-signed Vendor Lock kill-switch statement (ADR-0022), or null if none was ever issued.</summary>
public sealed record HeartbeatResponse(int NextIntervalSeconds, int JitterPercent, bool PendingCommands, int? PolicyVersion, bool WatchdogRestore = true,
    JsonObject? LockControl = null, bool SoftwareInventory = false);

// ---------- Security events ----------

public sealed record SecurityEventDto(Guid Id, Guid? DeviceId, string Type, string Severity, string Source, JsonNode? Details,
    bool? SignatureValid, string Status, DateTimeOffset CreatedAt, Guid? AcknowledgedBy, DateTimeOffset? AcknowledgedAt, Guid? ResolvedBy,
    DateTimeOffset? ResolvedAt, string? ResolutionNote, string? DeviceAssetId = null);

public sealed record ComponentBaselineDto(string Source, DateTimeOffset SetAt, Guid? SetBy, string? Reason, JsonNode? Components);
public sealed record ComponentChangeDto(string Class, string Change, string Component);
/// <summary>Baseline vs latest reported components (inventory v2), plus the latest security posture.</summary>
public sealed record DeviceComponentsDto(ComponentBaselineDto? Baseline, DateTimeOffset? ReportedAt, JsonNode? Current, JsonNode? Posture,
    IReadOnlyList<ComponentChangeDto> Changes);
public sealed record AcceptBaselineRequest(string? Reason);

public sealed record LifecycleActionRequest(string Reason);

public sealed record AgentReleaseDto(Guid Id, string Version, string Sha256, long SizeBytes, string Ring, string Status, int FailureCount, string? Notes,
    Guid CreatedBy, DateTimeOffset CreatedAt, bool HasRollback);
public sealed record PromoteReleaseRequest(string Ring);
public sealed record ReleaseActionRequest(string Reason);
public sealed record HaltResultDto(int PausedReleases);
public sealed record DeviceUpdateSettingsRequest(string Ring, string? PinnedVersion);
public sealed record DeviceUpdateSettingsDto(string Ring, string? PinnedVersion);
/// <summary>manifest: signed by the platform UpdateSigning key (kind upgrade|rollback, release_id, version, sha256, size_bytes, ...).</summary>
public sealed record UpdateOfferDto(System.Text.Json.Nodes.JsonObject Manifest, string PackagePath);
/// <summary>outcome: installed, failed or rolled_back.</summary>
public sealed record UpdateReportRequest(Guid ReleaseId, string Outcome, string? FromVersion, string? Detail);
public sealed record DeviceDetailRef(Guid Id, string LifecycleState);
/// <summary>sanitisation_method: nist_clear, nist_purge, crypto_erase, physical_destruction or devicesure_certified_wipe.</summary>
public sealed record RequestDecommissionRequest(string Reason, string SanitisationMethod, string? SanitisationEvidenceRef);
public sealed record VerifyDecommissionRequest(bool Approve, string Note);
/// <summary>certificate: the signed Devisafe wipe certificate (JCS body + key_id + signature, ES256 DER over the body without signature).</summary>
public sealed record WipeCertificateDto(System.Text.Json.Nodes.JsonObject Certificate);

// ---------- Vendor Lock (M3, ADR-0022) ----------

/// <summary>state: pending (requested, not yet on the device) | active | unlocked | not_applied (rejected, cancelled, expired or failed).</summary>
public sealed record VendorLockDto(Guid Id, string ReasonCategory, string Reason, string? EvidenceRef, string State, string CommandState, Guid RequestedBy,
    DateTimeOffset CreatedAt, DateTimeOffset? AppliedAt, DateTimeOffset? EndedAt, string? EndedBy, IReadOnlyList<UnlockCodeDto> Codes);
public sealed record UnlockCodeDto(Guid Id, string Kind, int Counter, int? ValidHours, Guid IssuedBy, string Reason, DateTimeOffset IssuedAt, DateTimeOffset? UsedAt);
/// <summary>kind: permanent | temporary (valid_hours 1–72).</summary>
public sealed record IssueUnlockCodeRequest(string Kind, int? ValidHours, string Reason);
public sealed record IssueRecoveryCodeRequest(string Reason);
/// <summary>code: shown once, "1234 5678 901". Read it out or send it to the customer; RDC keeps only the counter.</summary>
public sealed record UnlockCodeIssuedDto(string Code, UnlockCodeDto Issued);
public sealed record LockKillSwitchDto(int Seq, bool Active, string? Reason, Guid? SetBy, DateTimeOffset? SetAt);
public sealed record SetLockKillSwitchRequest(bool Active, string Reason);

/// <summary>kind: bitlocker_recovery | bios_supervisor. No secret value: reveal it with step-up.</summary>
public sealed record EscrowedSecretDto(Guid Id, string Kind, string Ref, DateTimeOffset CreatedAt, Guid? CreatedBy, DateTimeOffset? SupersededAt);
public sealed record RevealSecretRequest(string Reason);
public sealed record RevealedSecretDto(EscrowedSecretDto Secret, string Value);
/// <summary>oem: dell | hp | lenovo.</summary>
public sealed record NewBiosPasswordRequest(string Oem, string Reason);
public sealed record BitLockerEscrowRequest(string Volume, string ProtectorId, string RecoveryPassword);
public sealed record DecommissionDto(Guid Id, Guid DeviceId, string Status, string Reason, string SanitisationMethod, string? SanitisationEvidenceRef,
    Guid PerformedBy, DateTimeOffset RequestedAt, Guid? VerifiedBy, DateTimeOffset? CompletedAt, string? VerifierNote, DateTimeOffset? CertificateRevokedAt);

/// <summary>Acknowledge (note optional) or resolve (note required) an alert.</summary>
public sealed record AlertActionRequest(string? Note);

public sealed record QcQueueItemDto(Guid DeviceId, string RentfoxxyAssetId, string SerialNumber, string Model, string LifecycleState,
    bool CertificateOk, bool HeartbeatOk, string TestNotice, string? KeyProtection, DateTimeOffset? EnrolledAt, DateTimeOffset? LastSeenAt,
    DateTimeOffset? QcPassedAt);

// ---------- Customers and contracts (mirrored from the CRM; manual entry until Phase 3) ----------

public sealed record CreateCustomerRequest(string ErpCustomerId, string Name, string ManagementModel, string? SupportContact, string Reason);

public sealed record CustomerFlagsRequest(bool ManagementDisclosed, bool NoticesAllowed, bool LockAllowed, string Reason);

public sealed record CustomerDto(Guid Id, string ErpCustomerId, string Name, string ManagementModel, bool ManagementDisclosed, bool NoticesAllowed,
    bool LockAllowed, string? SupportContact, string? FlagsUpdatedBy, DateTimeOffset? FlagsUpdatedAt);

public sealed record CreateContractRequest(string ErpContractId, string Status, DateOnly? StartDate, DateOnly? EndDate, bool? LockAllowed,
    bool? NoticesAllowed, string Reason);

public sealed record ContractDto(Guid Id, string ErpContractId, Guid CustomerId, string Status, DateOnly? StartDate, DateOnly? EndDate,
    bool? LockAllowed, bool? NoticesAllowed, string? ErpOverdueCaseRef, string? OverdueCaseStatus = null, DateTimeOffset? OverdueCaseAt = null,
    string? CustomerName = null);

public sealed record AssignDeviceRequest(Guid ContractId, string Reason);

public sealed record AssignmentDto(Guid Id, Guid ContractId, string ErpContractId, string ContractStatus, Guid CustomerId, string CustomerName,
    bool LockAllowed, bool NoticesAllowed, string ManagementModel, DateTimeOffset DispatchedAt);

public sealed record FleetSummaryDto(
    int Total, int Enrolled, int Online, int Stale, int Offline, int NeverSeen, int OpenAlerts, int PolicyVersion, int OnCurrentPolicy,
    int OpenRecoveryCases, int Dispatched, int DispatchedEnrolled, double? EnrollmentRatePercent, int Commands24h, int FailedCommands24h,
    double? FailedRatePercent, double? ReceiptP50Seconds, double? ReceiptP95Seconds, int OpenOverdueCaseRefs, DateTimeOffset AsOf);

// ---------- Policies (Policy Manager v1) ----------

/// <summary>Null = not set at this scope (inherit). heartbeat_interval_seconds: 300–900.</summary>
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record PolicySettingsDto(int? HeartbeatIntervalSeconds, bool? LockAllowed);

public sealed record CreatePolicyRequest(string Name, string Scope, Guid? ScopeTargetId, PolicySettingsDto Settings, string RolloutRing, string Reason);

public sealed record UpdatePolicyRequest(PolicySettingsDto Settings, string RolloutRing, string Reason);

public sealed record PolicyActionRequest(string Reason);

public sealed record PolicyDto(Guid Id, string Name, int Version, string Scope, Guid? ScopeTargetId, PolicySettingsDto Settings, string RolloutRing,
    string Status, Guid CreatedBy, DateTimeOffset CreatedAt, Guid? PublishedBy, DateTimeOffset? PublishedAt, DateTimeOffset? RetiredAt);

public sealed record PolicyListDto(int CurrentVersion, IReadOnlyList<PolicyDto> Items);

// ---------- Commands (ADR-0006, ADR-0010) ----------

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateCommandRequest(string Type, System.Text.Json.Nodes.JsonObject? Payload, string Reason, int? ExpiresInSeconds,
    bool BusinessCriticalAcknowledged = false);

public sealed record CommandDto(Guid Id, Guid CorrelationId, Guid DeviceId, string Type, string Sensitivity, string State, string Reason,
    Guid RequestedBy, int ApprovalsRequired, int? PolicyVersion, string? KeyId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    DateTimeOffset? QueuedAt, DateTimeOffset? DeliveredAt, DateTimeOffset? ExecutedAt, string? ResultCode, string? ResultDetail, string? DeviceAssetId = null);

public sealed record CommandTransitionDto(string? From, string To, string ActorType, string ActorId, string? Reason, DateTimeOffset At);

public sealed record ApprovalDto(Guid ApproverId, string Decision, string? Comment, DateTimeOffset StepUpAuthAt, DateTimeOffset DecidedAt);

public sealed record CommandDetailDto(CommandDto Command, string DevicePresence, DateTimeOffset? DeviceLastSeenAt, string DeviceAssetId,
    IReadOnlyList<CommandTransitionDto> Transitions, IReadOnlyList<ApprovalDto> Approvals,
    System.Text.Json.Nodes.JsonObject? Receipt, System.Text.Json.Nodes.JsonObject? Result, NoticeDto? Notice,
    WipeDto? Wipe = null);

/// <summary>confirm_asset_id: required to approve a wipe, ignored otherwise.</summary>
public sealed record ApprovalRequest(string Decision, string? Comment, string? ConfirmAssetId = null);

public sealed record CancelCommandRequest(string Reason);

public sealed record AgentCommandsResponse(IReadOnlyList<System.Text.Json.Nodes.JsonObject> Commands);

// ---------- Notice templates (RDC-006) ----------

public sealed record CreateNoticeTemplateRequest(string Name, string Category, string Body, string Reason);

public sealed record UpdateNoticeTemplateRequest(string Category, string Body, string Reason);

public sealed record NoticeTemplateDto(Guid Id, string Name, string Category, string Body, int Version, string Status, Guid CreatedBy,
    DateTimeOffset CreatedAt, Guid? ApprovedBy, DateTimeOffset? ApprovedAt, DateTimeOffset? RetiredAt);

public sealed record NoticeDto(Guid? TemplateId, int TemplateVersion, string Category, string RenderedText, string SupportContact,
    DateTimeOffset? ShownAt, DateTimeOffset? DismissedAt);

// ---------- ERP sync (RDC-008) ----------

public sealed record ErpEventAckDto(Guid MessageId, string Status, string? Outcome, string? Error, bool Duplicate);

public sealed record ErpMessageDto(Guid MessageId, string Direction, string Type, string Status, string? Outcome, int Attempts, string? LastError,
    DateTimeOffset OccurredAt, DateTimeOffset? ReceivedAt, DateTimeOffset? DoneAt, DateTimeOffset? NextAttemptAt, System.Text.Json.Nodes.JsonNode? Payload);

public sealed record ErpSyncStatusDto(IReadOnlyDictionary<string, int> Inbox, IReadOnlyDictionary<string, int> Outbox, double? InboxLagSeconds,
    double? OutboxLagSeconds, int OpenMismatches, DateTimeOffset? LastReconciledAt, string? LastReconcileError, int? LastReconcileChecked,
    bool CrmConfigured, DateTimeOffset AsOf);

public sealed record MismatchDto(Guid Id, string AssetId, string Kind, string? CrmValue, string? RdcValue, string Status, DateTimeOffset DetectedAt,
    DateTimeOffset LastSeenAt, Guid? ReviewedBy, DateTimeOffset? ReviewedAt, string? ReviewNote);

// ---------- Recovery cases ----------

public sealed record CreateRecoveryCaseRequest(Guid DeviceId, Guid? ContractId, string? ErpCaseRef, string Reason);

public sealed record RecoveryNoteRequest(string Body);

public sealed record AssignRecoveryOwnerRequest(Guid OwnerId, string Reason);

public sealed record RecoveryStatusRequest(string Status, string? Disposition, string Reason);

public sealed record RecoveryNoteDto(Guid Id, Guid AuthorId, string Body, DateTimeOffset CreatedAt);

public sealed record RecoveryCaseDto(Guid Id, Guid DeviceId, string? AssetId, Guid? ContractId, string? ErpContractId, string? ErpCaseRef, Guid OpenedBy,
    Guid? OwnerId, string Status, string? Disposition, DateTimeOffset CreatedAt, IReadOnlyList<RecoveryNoteDto>? Notes);

// ---------- Users, break-glass, audit export (RDC-010) ----------

public sealed record SetUserStatusRequest(string Status, string Reason);

public sealed record BreakGlassRequest(IReadOnlyList<Role> Roles, string Reason);

public sealed record BreakGlassDecisionRequest(string Reason);

public sealed record BreakGlassActivationDto(Guid Id, Guid UserId, string Subject, IReadOnlyList<Role> Roles, string Status, string Reason, Guid RequestedBy,
    DateTimeOffset RequestedAt, Guid? ApprovedBy, DateTimeOffset? ApprovedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? EndedAt);

// ---- Tenancy (M1) ----

public sealed record TenantDto(Guid Id, string Slug, string LegalName, string DisplayName, string? RegistrationNo, string? Gstin, string KycStatus,
    string Plan, int DeviceQuota, string Region, string? SupportContact, Guid? DevicesureOrgId, string Status, string? SuspendedReason, bool IsPlatform,
    DateTimeOffset CreatedAt, long? ActiveDevices = null, int OfflineAlertDays = 3, string CustomerType = "vendor",
    bool LocationEnabled = false, bool SoftwareInventoryEnabled = false);

public sealed record CreateTenantRequest(string Slug, string LegalName, string DisplayName, string? RegistrationNo, string? Gstin, string Plan,
    int DeviceQuota, string? SupportContact, string Reason, string? CustomerType = null);

public sealed record TenantActionRequest(string Reason);

public sealed record UpdateTenantSettingsRequest(string DisplayName, string? SupportContact, string Reason, int? OfflineAlertDays = null,
    bool? LocationEnabled = null, bool? SoftwareInventoryEnabled = null);

public sealed record IdentityProviderDto(Guid Id, string Issuer, string Audience, string DisplayName, string Status, DateTimeOffset CreatedAt);

public sealed record CreateIdentityProviderRequest(string Issuer, string Audience, string DisplayName, string Reason);

/// <summary>Same BIOS serial enrolled in more than one tenant: possible resale or fraud, for operator review.</summary>
public sealed record SerialConflictDto(string SerialNumber, int TenantCount, IReadOnlyList<Guid> TenantIds);

// ---- Built-in accounts and support grants (M1) ----

public sealed record CreateUserRequest(string Email, string DisplayName, string Reason);

public sealed record CreatedUserDto(Guid Id, string Email, string DisplayName, string SetupToken, DateTimeOffset SetupExpiresAt);

public sealed record SetupRequest(string SetupToken, string Password);

public sealed record SetupResponse(string OtpauthUri, string Secret);

public sealed record SetupVerifyRequest(string SetupToken, string Code);

public sealed record LoginRequest(string Organisation, string Email, string Password, string Code);

public sealed record LoginResponse(string AccessToken, DateTimeOffset ExpiresAt, string TenantSlug, string TenantDisplayName);

public sealed record InviteOwnerRequest(string Email, string DisplayName, string Reason);

/// <summary>target_tenant_id names whom to ask; the caller still acts in the platform tenant until the grant is approved.</summary>
public sealed record RequestSupportGrantRequest(Guid TargetTenantId, string Reason);

public sealed record SupportGrantDto(Guid Id, Guid TenantId, string? TenantName, Guid RequestedBy, string RequestedByEmail, string Reason, string Status,
    DateTimeOffset RequestedAt, Guid? DecidedBy, DateTimeOffset? DecidedAt, DateTimeOffset? ExpiresAt);

// ---------- Lost mode and location (ADR-0025) ----------

/// <summary>state: pending | active | ended | not_applied. location_status: ok | windows_location_off | no_fix | banner_not_shown (null = no report yet).</summary>
public sealed record LostModeDto(Guid Id, string Category, string Reason, string State, string CommandState, Guid RequestedBy, DateTimeOffset CreatedAt,
    DateTimeOffset? AppliedAt, DateTimeOffset? EndedAt, string? EndedBy, string? LocationStatus, DateTimeOffset? LocationStatusAt);
public sealed record LocationSampleDto(Guid Id, Guid LostModeId, double Latitude, double Longitude, int AccuracyM, DateTimeOffset CapturedAt, DateTimeOffset ReceivedAt);

// ---------- Remote wipe (ADR-0026) ----------

/// <summary>state: pending | sent (accepted, no result) | started (signed by the device, not proof) | verified | not_applied.
/// still_reporting: the same installation reported long after the start, so it was not erased.</summary>
public sealed record WipeDto(Guid Id, string Purpose, string State, string CommandState, string Reason, string LegalReference, string? SafeguardOverride,
    Guid RequestedBy, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, bool StillReporting, DateTimeOffset? VerifiedAt, Guid? VerifiedBy,
    string? VerificationMethod, string? EvidenceRef);
/// <summary>method: technician_inspection | autopilot_setup_screen.</summary>
public sealed record VerifyWipeRequest(string Method, string EvidenceRef);
/// <summary>allowed: this laptop may be wiped now. by_operator: the server's own list says so. can_change: the console may allow it.</summary>
public sealed record WipePermitDto(bool Allowed, bool ByOperator, bool CanChange, Guid? AllowedBy, DateTimeOffset? AllowedAt, DateTimeOffset? ExpiresAt);
/// <summary>confirm_asset_id: required to allow, ignored otherwise.</summary>
public sealed record SetWipePermitRequest(bool Allowed, string? ConfirmAssetId, string Reason);

// ---------- Installed software (ADR-0025) ----------

public sealed record SoftwareItemDto(string Name, string? Version, string? Publisher);
public sealed record DeviceSoftwareDto(DateTimeOffset? ReportedAt, IReadOnlyList<SoftwareItemDto> Items);
public sealed record SoftwareSummaryDto(string Name, string? Version, string? Publisher, int Devices);
public sealed record SoftwareDeviceDto(Guid DeviceId, string? AssetId, string? Version, DateTimeOffset ReportedAt);

// ---------- Alert delivery (ADR-0025) ----------

/// <summary>target is masked for webhooks (scheme and host only): the full URL may itself be a credential.</summary>
public sealed record AlertChannelDto(Guid Id, string Kind, string Name, string Target, string MinSeverity, bool Enabled, DateTimeOffset CreatedAt,
    int Pending, DateTimeOffset? LastDeliveredAt, string? LastError, DateTimeOffset? LastErrorAt);
/// <summary>kind: email | webhook. target: an email address or an https URL.</summary>
public sealed record CreateAlertChannelRequest(string Kind, string Name, string Target, string MinSeverity, string Reason);
/// <summary>signing_secret: webhooks only, shown once.</summary>
public sealed record AlertChannelCreatedDto(AlertChannelDto Channel, string? SigningSecret);
public sealed record AlertChannelActionRequest(string Reason);

// ---------- Bulk import, export, compliance (ADR-0025) ----------

public sealed record ImportDevicesRequest(string Csv, bool DryRun, string Reason);
public sealed record ImportRowErrorDto(int Line, string Code, string Message);
/// <summary>applied is false for a dry run and whenever any row has an error: an import is all or nothing.</summary>
public sealed record ImportDevicesResult(bool Applied, int Rows, int New, int Unchanged, IReadOnlyList<ImportRowErrorDto> Errors);
/// <summary>Counts over managed devices with the agent installed. unknown = not reported or not readable.</summary>
public sealed record ComplianceCheckDto(string Check, int Passing, int Failing, int Unknown);
public sealed record ComplianceDto(int Devices, int Compliant, int NeedsAttention, int Unknown, IReadOnlyList<ComplianceCheckDto> Checks, DateTimeOffset AsOf);
