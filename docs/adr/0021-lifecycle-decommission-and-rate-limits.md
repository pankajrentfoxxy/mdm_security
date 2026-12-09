# ADR-0021: Lifecycle (return, reimage, decommission) and rate limits

Status: accepted (Phase M2).

## Decision
- **Return** (`lifecycle_manage`): dispatched → returned, closes the active assignment. This is for tenants without an ERP feed; the CRM's `device.returned` does the same for RentFoxxy.
- **Reimage** (`lifecycle_manage`): from returned or any warehouse state → reimaging. It **revokes the active enrollment** (its certificate gets 401 from the next request) and cancels every command not yet receipted. Re-enroll with a new token; enrollment moves the device to provisioning and QC as before.
- **Decommission** (two people):
  1. `decommission_request`: reason, sanitisation method (`nist_clear`, `nist_purge`, `crypto_erase`, `physical_destruction`, `devicesure_certified_wipe`) and an evidence reference. Only from a warehouse state. One pending request at a time.
  2. `decommission_verify`, with step-up, by **a different person** (403 `same_person`; the DB check `verified_by <> performed_by` backs it). Approve: certificate revoked, open commands cancelled, state `decommissioned`, ERP event `device.decommissioned`. Send back: the request is marked rejected and a new one can be made.
  - Every step needs a reason or note of at least 10 characters and is audited.
- **Rate limits** (fixed one-minute windows, after authentication so the key is the verified tenant or device, never a caller-chosen value). Over the limit: 429 `rate_limited` with `Retry-After`. Reads by people are not limited. Defaults in `RateLimits:*`:
  - admin writes: 600 per tenant;
  - command requests: 120 per tenant;
  - agent requests: 60 per device;
  - public endpoints (sign-in, setup, enrollment): 120 per client IP.
- **Mass action.** When one person requests 10 or more sensitive or destructive commands within an hour, a critical `mass_action` alert is raised (once per hour per person). It does not block anything; the approvals already do.

## Deviations
- The limiter is **in memory per API instance**. With N instances the effective limit is N times the setting. A shared store (Redis) is a deploy change for M5.

## Tests
- `Return_reimage_revokes_the_certificate_and_allows_re_enrollment`
- `Decommission_needs_a_second_person_and_its_certificate_is_refused_afterwards`
- `Command_requests_are_rate_limited_per_tenant`
- `Ten_sensitive_requests_in_an_hour_raise_a_mass_action_alert`
- The cross-tenant 404 sweep covers the new id routes.

## Amendment (Phase M3): verifier and Devisafe wipe certificate
- **Who verifies.**
  - Only a **Security Approver** may verify, and never the requester. Operations loses `decommission_verify`.
  - Operations or a technician does the wipe and requests. A Security Approver checks the evidence and verifies.
  - Same-person is still refused by the API and the DB.
- **Devisafe wipe certificate.**
  - `GET /v1/devices/{id}/decommission/certificate` returns `devisafe.wipe_certificate.v1`: device identifiers, method, evidence reference,
    requester, verifier and the times.
  - It is signed ES256 over JCS with the platform `CertificateSigning` key and rebuilt from the stored record on each request, so it is always
    the same document.
  - Anyone can check it with the public keys at `GET /v1/certificate-keys`.
  - The evidence stays a reference (assumption M2-8). M6 links DeviceSure reports.
