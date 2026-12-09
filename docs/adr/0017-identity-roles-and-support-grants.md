# ADR-0017: Built-in accounts, per-tenant SSO, 9 + 3 roles and support grants

Status: accepted (Phase M1). Amends P0-1 to P0-3 (IdP-only identity) and ADR-0014 (break-glass).

## Decision
- **Roles.**
  - Tenant roles: Tenant Owner, Tenant Admin, Operations, Finance, Security Admin, Security Approver, Technician (was IT Support), Auditor, Support (granted only by a support grant).
  - Platform roles: Platform Owner, Platform Support, Platform Compliance.
  - Roles are resolved per tenant. Platform roles only take effect in the platform tenant, and tenant roles never do (`Rbac.FitsTenant`).
  - Only an owner may grant TenantOwner or PlatformOwner.
  - The migration renamed `platform_admin` → `tenant_admin` and `it_support` → `technician`.
- **Built-in accounts.**
  - Email + password + TOTP (RFC 6238, ±1 step, a code is never accepted twice).
  - Passwords use PBKDF2-SHA256 with 600k iterations.
  - Invitation tokens are single use and last 72 h; they encode the tenant.
  - Lockout: 5 failures → 15 minutes, doubling up to 24 h.
  - Tokens are ES256, signed in the KMS, with issuer `urn:device-secure:built-in`, claim `tid`, and 8 h life.
  - Sign-in asks for the organisation slug: the same email may exist in two tenants.
- **Per-tenant OIDC.** Issuers in `identity_providers` are validated through discovery. Each issuer maps to exactly one tenant, and users still need a role there.
- **Support grants.**
  - Platform Support requests a grant with a reason.
  - A Tenant Admin of that tenant approves it, with step-up; the grant lasts 4 h. The admin can reject or revoke it.
  - The platform user then sends `X-Rdc-Support-Grant`, acts inside the tenant with role Support (read-only), and every audit row carries `support_grant_id`.
  - Requests, approvals and denials appear in the tenant's own audit log.
- **Suspension.** A suspended tenant can sign in and read. Writes, enrollment and new commands get 403 `tenant_suspended`. Devices are not touched.

## Deviations
- **Passkeys (WebAuthn)** are deferred to M4. They need a browser ceremony and attestation policy; TOTP covers MFA now.
- **Argon2id** (named in the M0 plan) is not in the .NET base library. PBKDF2 at OWASP-2023 parameters avoids a new crypto dependency. Revisit in M4.
- **SAML** is deferred (M4).
- **Per-tenant break-glass:** the break-glass accounts still live only in `Auth:TenantId` (RentFoxxy).

## Tests
- `Built_in_accounts_need_password_and_totp_and_stay_in_their_tenant`
- `Support_access_needs_a_grant_the_tenant_approves`
- `Suspended_tenants_cannot_change_anything_or_enroll`
- The role-matrix test over all 12 roles
