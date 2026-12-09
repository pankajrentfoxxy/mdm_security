# Threat model v1 (STRIDE) — draft for security review

Scope: Windows agent, Agent Gateway, control backend, ERP link, admin UI. Status: Phase 0 draft; revisit each phase and before the external pen test.

## Trust boundaries
1. Laptop (customer-controlled, possibly local admin) ⇄ Agent Gateway (internet, mTLS).
2. Admin browser ⇄ admin ingress (internet, OIDC + MFA).
3. CRM ⇄ RDC ERP endpoints (HMAC-signed webhooks, service auth).
4. Backend ⇄ PostgreSQL / RabbitMQ / object storage / KMS (private network, managed identities).
5. Service (session 0) ⇄ session host (user session) via ACL'd named pipe.

## Threats and mitigations

| # | Component | STRIDE | Threat | Mitigation | Status |
|---|---|---|---|---|---|
| T1 | Agent | Spoofing | Attacker impersonates a device to send telemetry or fetch commands | Per-device client cert from RDC private CA; identity from cert, never body; revoked/unknown cert → 401 + `unenrolled_telemetry` | Phase 1 |
| T2 | Agent | Spoofing | Fake backend sends commands | Agent pins CA + command-signing keys; verifies ES256 over JCS; rejects unknown `key_id` | **Done (Phase 2)**: `CommandValidator` (ADR-0010); unit tests + simulator forged-envelope scenarios |
| T3 | Agent | Tampering/Replay | Replayed or redirected command | `device_id` + `cert_thumbprint` binding, `nonce` + persisted replay cache ≥ max expiry, `expires_at`, 5-min future skew limit, policy-version floor | **Done (Phase 2)**: persisted `CommandJournal`; replay/wrong-device/expired/skew/stale-policy tests |
| T4 | Agent | Elevation | Local unprivileged process abuses agent | No listening ports (verified 0 on HP run); no kernel drivers; named pipe `rdc-session-host` ACL (deny NETWORK, INTERACTIVE read/write; client session from the OS) since Phase 2 (ADR-0011). **Deviation: Phase 1 runs as LocalSystem (ADR-0007)**; split planned Phase 4 | Partial (Phase 1) |
| T5 | Agent | Tampering | Local admin extracts software key (no TPM 2.0) | Key non-exportable; cert bound to serial; key protection level visible; anomaly alerts. **Residual risk acceptance needed for no-TPM units.** | **Done (Phase 1)**: TPM 2.0 key via Platform Crypto Provider, else non-exportable software key; level shown per device |
| T6 | Agent | DoS (by design) | Customer uninstalls agent | Allowed, never blocked; raises `agent_missing` after stale threshold; no persistence claims | Phase 4 |
| T7 | Backend | Elevation | Insider requests and approves own lock | Approver ≠ requester in service **and** DB trigger (`rdc_approvals_no_self_approval`); step-up within 5 min | **Done (Phase 2)**: `self_approval` 403 + DB trigger; approval needs `command_approve` + step-up; test `Lock_needs_an_independent_approver…` |
| T8 | Backend | Repudiation | Admin denies an action / edits history | Hash-chained append-only audit; app DB role has INSERT/SELECT only; trigger blocks UPDATE/DELETE/TRUNCATE for every role; EF guard; nightly verification + KMS-signed digest to WORM storage | **Done (Phase 0)** |
| T9 | Backend | Tampering | DBA edits an audit row with triggers disabled | Chain verification detects it (`hash_mismatch` at the exact seq); daily digests in immutable storage prove the prior head | **Done (Phase 0)** |
| T10 | Backend | Elevation | Endpoint added without authorisation | Startup refuses unclassified endpoints; test enumerates every admin endpoint for 401/403 | **Done (Phase 0)** |
| T11 | Backend | Elevation | Platform Admin grants themselves a role | Self-grant refused (API + DB check); second-admin rule for elevated roles Phase 3 | Partial (Phase 0) |
| T12 | Backend | Info disclosure | Telemetry over-collection | Versioned allow-list schema shared by agent and backend; backend rejects unknown fields (400 `unknown_field`), stores nothing invalid (ADR-0009) | **Done (Phase 1)** |
| T13 | ERP link | Spoofing/Replay | Forged or replayed ERP event | HMAC-SHA256 over raw body + timestamp; 5-min window; `message_id` dedupe | Phase 3 |
| T14 | ERP link | Elevation | ERP event triggers punitive action | ERP events create/update cases only; policy check refuses ERP-originated commands; explicit test "overdue → zero commands" | Phase 3 |
| T15 | Admin UI | Spoofing | Stolen session token | OIDC PKCE, MFA, 8 h absolute + 30 min idle, session storage only, step-up for sensitive actions | Phase 0 (API side) |
| T16 | KMS | Info disclosure | Signing key theft | Keys only in KMS/HSM; dev stub refuses Production; rotation runbook; key-compromise runbook | Phase 0 (interface) / 5 |
| T17 | All | DoS | Flood of agent traffic | Gateway rate limits; long-poll caps; 10k-device load test | Phase 1–4 |
| T18 | Agent edge | Spoofing | Attacker sends a forged forwarded-certificate header | Header honoured only with the gateway shared secret (constant-time compare); API reachable only via the gateway in that topology; separate agent port (ADR-0008) | **Done (Phase 1)** |
| T19 | Agent | Spoofing | Device cert + key copied to other hardware | TPM keys are non-copyable; inventory serial ≠ enrolled serial → 409 + high `cert_invalid` security event | **Done (Phase 1)** (alert only, never automatic action) |
| T20 | Enrollment | Spoofing | Stolen enrollment token used on another laptop | Token single-use, 24 h, bound to the asset; BIOS serial must match the registered serial (409 `serial_conflict`) | **Done (Phase 1)** |
| T21 | Backend | DoS | Unknown-cert flood fills `security_events` | One row per rejected request today; de-duplicate per thumbprint + gateway rate limits | Open (Phase 4) |
| T22 | Backend | Tampering | Forged receipt/result claims a lock happened | Receipts, results and agent security events are device-signed (JCS, cert key) and verified against the mTLS client cert; bad signature → 400 + `signature_mismatch`; only EXECUTED (signed result) shows success | Done (Phase 2) |
| T23 | Agent | Repudiation / DoS | Command executed twice after lost ack / redelivery | Journal written before receipt; receipt-then-execute; 409 on receipt = never execute; stored signed result re-sent; backend keeps first result, terminal rows immutable (DB guard) | Done (Phase 2) |
| T24 | Backend | Elevation | ERP/automation path issues a lock | Command request requires a human `User` actor with the sensitive permission; ERP endpoints have no command route; `automation_not_allowed` 403. ERP inbox handlers have no path to commands or notices; `Overdue_event_produces_zero_commands_and_zero_notices` | **Done (Phase 3)** |
| T25 | Agent | Spoofing | Another local process talks to the service pipe pretending to be the session host | Pipe gives no command input to the service; the service only sends lock requests and reads a result code; worst case a local user fakes `ok` for their own session (the backend still only shows what the agent signed). Accepted for MVP; host signature check Phase 4 | Accepted (Phase 2) |
| T26 | Backend | DoS | Long-poll holds 10k connections | 25–30 s holds, async I/O, RabbitMQ wake-up; load test Phase 4 | Open |
| T27 | ERP webhook | Spoofing/Replay | Forged or replayed CRM event changes dispatch | HMAC-SHA256 over timestamp+method+path+body, ±5 min, constant-time compare, per-direction secrets with rotation; `message_id` dedup; schema with no unknown fields; no secret = 503 | Done (Phase 3) |
| T28 | ERP webhook | Elevation | CRM event sets consent flags or triggers lock/notice | Schema has no flag fields; handlers never set flags; ERP actor cannot request commands | Done (Phase 3) |
| T29 | Notices | Tampering | Requester puts free text on a customer's screen | Payload = template id only; server renders approved text; signed payload; author ≠ publisher; payment needs independent approver | Done (Phase 3) |
| T30 | Identity | Elevation | Break-glass abused as a standing super-user | Sealed accounts, two-admin activation (DB check), 4 h, critical security event, every action flagged | Done (Phase 3) |
| T31 | Audit export | Information disclosure | Bulk export of audit data | `audit_export` permission, step-up, reason, row cap, export logged with SHA-256 before the file is returned; CSV formula-injection guard | Done (Phase 3) |
| T32 | CRM module | Tampering | RDC reconcile route used to read CRM data | Separate router, RDC signature only (CRM JWTs refused), read-only, returns asset ids/serials/status/contract only | Done (Phase 3) |

## Open questions for humans
- Confirm Entra token shape (amr/acrs/auth_time) for step-up — see ASSUMPTIONS P0-1.
- Accept residual risk T5 for no-TPM refurbished units?
