# Phase M1 report: multi-tenancy retrofit

## Built

### Tenancy kernel and schema (ADR-0015)
- **New Tenancy module.**
  - Tables `tenants` and `identity_providers`.
  - Operator API under `/v1/platform/*`: tenants list/create/suspend/reactivate, owner invitations, serial conflicts.
  - Tenant API under `/v1/tenant`: settings, SSO providers.
- **Isolation.**
  - `tenant_id` on 30 tables, with an EF global filter, composite FKs `(tenant_id, x) → (tenant_id, id)` and tenant-leading uniques.
  - RLS `ENABLE` + `FORCE` with the same policy on every table. `rdc_app` stays non-BYPASSRLS.
  - Operator reads go through two audited SECURITY DEFINER functions (device counts, cross-tenant serial conflicts) owned by NOLOGIN `rdc_platform`.
  - A request that supplies a different tenant id is refused with `tenant_mismatch` and audited.
- **Per tenant:** audit hash chain and digests (`tenants/{id}/audit/…`), outbox relay, `tenant_id` header on RabbitMQ messages, background jobs.
- **RentFoxxy back-fill.**
  - `--migrate --dry-run` prints rows before, after and in RentFoxxy for every table.
  - The real run commits only if every count matches.

### Keys (ADR-0016)
- Per-tenant command-signing key, device CA intermediate (under a platform root), unlock root and secret-wrap key, all through the KMS port. The dev KMS holds throwaway keys under `.local/`.
- Device certificates carry the tenant (`O=tenant:{id}`) and must chain to exactly that tenant's intermediate.
- The envelope carries `tenant_id`, and agents pin only their tenant's keys.
- RentFoxxy keeps its old signing key and old certificates, so the fleet does not need to re-enroll.

### Identity (ADR-0017)
- 9 tenant roles and 3 platform roles. Roles are resolved per tenant; platform roles count only in the platform tenant. Only owners can grant owner roles.
- **Built-in accounts:**
  - Invitation link → password → TOTP enrolment → sign in with organisation, email, password and code.
  - Lockout: 5 failures → 15 minutes, doubling up to 24 h.
  - ES256 tokens are signed in the KMS.
- Per-tenant OIDC providers, validated through discovery.
- **Support grants:** Platform Support requests; the Tenant Admin approves with step-up; access is read-only for 4 h; every audit row carries the grant id; the tenant can revoke at any time.
- **Tenant suspension:** reads continue; writes, enrollment and commands stop; devices are untouched.
- **CLI:** `--create-owner <slug> <email> <name>`.

### Admin UI (Device Secure brand)
- **Branding:** Mantine theme from `docs/brand/tokens.css` (teal-800 action colour, Plus Jakarta Sans), logo, favicon, title.
- **Sign-in:** company SSO or a Device Secure account. `/setup?token=` handles password and authenticator enrolment.
- **Header switcher** for platform users: "Platform console" or a tenant under an active grant. While a grant is in use, an orange "support access, read-only, audited" banner shows on every page.
- **Tenants (operator console):**
  - List with device counts and quota.
  - Onboard tenant; invite owner (one-time link); suspend and reactivate.
  - Request support access; my requests; BIOS-serial conflicts.
- **Support access (tenant):** approve, reject, end now.
- **Organisation:** name and support contact; SSO providers (add, disable); invite Device Secure users.
- **Role labels:** human role names; the role picker offers only tenant roles.

### Fixes found by the new tests
These were pre-existing and returned 200 with empty data for unknown ids. No other tenant's data was exposed:
- `GET /v1/devices/{id}/heartbeats` now returns 404 for an id that is not in your tenant.
- `GET /v1/customers/{id}/contracts` now returns 404 for an id that is not in your tenant.

## Verified

| Check | Result | Evidence |
|---|---|---|
| Every endpoint as tenant A with tenant B's ids → 404 | Pass. All id routes × all of B's ids (devices, commands, templates, policies, recovery cases, contracts, customers, users, role assignments): more than 200 probes, no 2xx/409/422. B's ids and asset/serial never appear in any of A's list responses | `TenancyTests.Every_endpoint_answers_404_for_another_tenants_ids` |
| App role without the tenant setting sees zero rows | Pass. Every table with `tenant_id` (≥ 30, ≥ 15 holding data) returns 0. All have RLS enabled and forced. `rdc_app` is not superuser or BYPASSRLS. Heartbeat partitions are denied. A forged insert into another tenant is refused by WITH CHECK | `TenancyTests.Rls_returns_zero_rows_without_the_tenant_setting` |
| An agent of tenant A rejects a command signed with tenant B's key | Pass. Key ids and public keys are disjoint; B's envelope verifies under none of A's pinned keys, so the agent's validator returns `unknown_key` or `signature_mismatch`. A certificate claiming another tenant is refused with 401 | `TenancyTests.Tenant_keys_and_certificates_are_not_interchangeable`; agent `Tampered_unsigned_or_unknown_key_envelopes_are_signature_mismatches`; simulator forged envelopes 6/6 refused |
| RentFoxxy row counts match after migration | Pass. Test DB: Phase-3 schema + seed → dry run keeps nothing → real run: before = after = RentFoxxy on every table, roles renamed, idempotent. **Dev DB, applied:** every table matched (audit_events 1989, devices 171, heartbeats 854, commands 241, command_transitions 1446, users 5, …), 2 tenants, 30 RLS tables | `TenancyTests.Backfill_keeps_every_row_and_assigns_it_to_rentfoxxy`; `--migrate` output on the dev DB (backup taken first) |
| Supplied tenant id that differs is rejected and audited | Pass (query and body), audited `access.tenant_mismatch` | `TenancyTests.A_supplied_tenant_id_that_differs_is_rejected_and_audited` |
| Support grant flow | Pass. Nothing before approval; another tenant's admin gets 404; 4 h; read-only (write 403); tenant sees the request, approval and denial; every row carries the grant id; revoke ends it | `TenancyTests.Support_access_needs_a_grant_the_tenant_approves` |
| Built-in accounts | Pass. Weak password refused; setup token single use; TOTP code not replayable; same credentials fail in another organisation; lockout 429 `login_locked` | `TenancyTests.Built_in_accounts_need_password_and_totp_and_stay_in_their_tenant` |
| Suspension | Pass. Reads 200; writes and enrollment `tenant_suspended`; reactivation restores enrollment | `TenancyTests.Suspended_tenants_cannot_change_anything_or_enroll` |
| Operator sees aggregates only | Pass. Counts and serial conflicts; `/v1/devices` 403 without a grant; the view is audited | `TenancyTests.Operator_sees_counts_and_serial_conflicts_but_no_tenant_rows` |
| Audit chain per tenant | Pass. Both chains verify; counts are per tenant; B's chain starts from genesis | `TenancyTests.Audit_chains_are_per_tenant` |
| No code bypasses the tenant filter; platform-table list pinned; FKs and indexes tenant-scoped | Pass | Architecture tests (8/8) |
| Role matrix, all 12 roles | Pass. Platform roles probed in the platform tenant | `Every_denied_cell_in_the_role_matrix_returns_403` |
| Phase 0–3 tests stay green | Pass. Backend unit 47/47, architecture 8/8, integration 69/69, agent 28/28, admin-ui 3/3, crm-module 4/4; Release build 0 warnings; `npm audit` 0 high | Local runs on the final commit |
| Simulator on the migrated dev DB | Pass. 20 devices enrolled with per-tenant certificates; 60 heartbeats, 0 errors; 30/30 commands delivered, receipt p95 0.29 s; 6/6 forged envelopes refused | `rdc-sim --devices 20 --minutes 1 --commands 30` |
| Admin UI | Typecheck, tests and build pass; API client regenerated. **Not visually checked:** the Chrome extension was not connected. Built-in login was checked end to end against the dev API | `npm run build`; dev-owner setup + login through the API |
| CI | Backend and agent jobs green on the first M1 push. Admin-ui failed only because the generated client was stale; fixed in this commit | GitHub Actions |

## Assumptions used and superseded ADRs
- New assumptions M1-1 to M1-7 in `docs/decisions/ASSUMPTIONS.md`. They cover:
  - Fixed tenant ids.
  - The static IdP belongs to RentFoxxy.
  - ERP stays single-tenant until M4.
  - Support is read-only.
  - The organisation slug is entered at sign-in.
  - Serial conflicts are flagged, never blocked.
- New ADRs:
  - ADR-0015: isolation.
  - ADR-0016: keys and CA.
  - ADR-0017: identity and support grants.
- Amended ADRs: 0003, 0010 and 0014. ADR-0008's single CA is superseded by ADR-0016. Each is marked in its Status line.
- New runbook: `docs/runbooks/tenancy.md` (migration, first owner, support access, suspension, key compromise).
- `local-dev.md` uses the new role names.
- README rewritten as Device Secure, with the honest-limits table.

## Deviations from the prompt
1. **Session-level `set_config` instead of `SET LOCAL`.** It is re-checked per command, and RLS still fails closed (ADR-0015).
2. **Passkeys deferred to M4.** TOTP is the MFA for built-in accounts now.
3. **PBKDF2-SHA256 (600k) instead of Argon2id.** This avoids a new crypto dependency; revisit in M4.
4. **SAML deferred to M4.** OIDC per tenant is done.
5. **The agent does not compare the envelope's `tenant_id` with its own.** Key pinning is the enforcement.
6. **ERP sync is single-tenant (RentFoxxy) until M4.**
7. **Break-glass accounts exist only in RentFoxxy.** Per-tenant break-glass comes with self-serve onboarding (M4).
8. **`devices.ownership_proof_ref` was not added.** It moves to M4 with its UI, so the column and its rules land together.
9. **Key rotation with overlap is designed, not built (M4).**
10. **Playwright UI smoke tests are not added yet.**

## Risks and questions for the founder
- **B1, platform root key custody:** still open and due now. Name two custodians and pick the KMS (B4: Azure Key Vault Managed HSM or Premium in Central India?). Until then, only the dev KMS exists.
- **RentFoxxy's DeviceSure org id:** if you have it, we can set `tenants.devicesure_org_id` now (M1-1).
- **IdP:** does RentFoxxy staff keep the current company IdP (stays tenant #1's SSO), or move to built-in accounts?
- **Support grants:** is read-only for 4 h right, or do you need a write-capable support mode (needs a new role and two-person approval)?
- **Risk:** a raw SQL query that forgets `current_setting('rdc.tenant_id')` fails loudly (RLS), never silently. A raw ADO connection would read nothing, so code must use `db.Database.SqlQuery`. This is documented in ADR-0015.
- **Still open:** B2–B8 from the M0 report.

## Next phase plan: M2 (tamper, lifecycle, updates, hardening; M0 plan §7)
- **Telemetry v2**, with an ADR and privacy rows: component serials, SMART, battery health, and posture (Defender, firewall, Windows Update age, local admin).
- **Component baselines and change alerts.**
- **Tenant-scoped alert catalogue v1**, built on `security_events`.
- **Agent resilience:** watchdog, SCM recovery, Safe Mode registration, an uninstall event.
- **Service-account split:** a virtual account plus a narrow privileged helper (closes P1-10).
- **Signed updater:** rings, rollback, kill switch.
- **Lifecycle:** return, reimage, re-enroll, and decommission with an independent verifier.
- **Per-tenant rate limits** and a backup/restore runbook.

Waiting for "start the next phase".
