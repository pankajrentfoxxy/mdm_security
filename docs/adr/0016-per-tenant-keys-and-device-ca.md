# ADR-0016: Per-tenant signing keys, device CA intermediates and unlock roots

Status: accepted (Phase M1). Amends ADR-0003 and ADR-0010. Supersedes ADR-0008's single device CA.

## Decision
- **Keys are addressed by `KeyRef(Purpose, TenantId?)`.**
  - Each tenant gets CommandSigning, DeviceCa, UnlockRoot and SecretWrap, created by `EnsureTenantKeysAsync` before the tenant row exists.
  - The platform keeps PlatformRootCa, AuthTokenSigning and AuditDigest.
- **Key ids are scoped by tenant:** `{prefix}-{tenant12}-{purpose}-{n}`.
- **RentFoxxy keeps its pre-tenancy command-signing key**, so agents enrolled before M1 stay valid.
- **Device certificates.**
  - The chain is platform root → tenant intermediate (stored in `tenants.device_ca_certificate_pem`) → device certificate.
  - The device subject is `CN={device}, OU=RDC Device, O=tenant:{tid}`, with SANs `urn:rdc:device` and `urn:rdc:tenant`.
  - Validation requires that the issuer is exactly the claimed tenant's intermediate.
  - Legacy certificates (no tenant in the subject) validate against the old CA and map to RentFoxxy.
- **Command envelope.**
  - It carries `tenant_id` and is signed with that tenant's key.
  - At enrollment, the agent receives only its tenant's public keys and pins them.
  - A tenant-B envelope therefore fails as `unknown_key` or `signature_mismatch` on a tenant-A agent.
- **Unlock roots** are created now and used in M3, for HKDF per device and code.

## Not done in M1
- The agent does not compare the envelope's `tenant_id` with its own; key pinning is the enforcement.
- Key rotation with overlap is designed but not built (M4).
- The development KMS writes throwaway keys under `.local/`. No real keys are generated or committed.

## Tests
- `Tenant_keys_and_certificates_are_not_interchangeable`, which covers:
  - Disjoint key ids and public keys.
  - B's envelope verifies under none of A's keys.
  - A forged certificate claiming another tenant is refused with 401.
- The agent test `Tampered_unsigned_or_unknown_key_envelopes_are_signature_mismatches`.
- The simulator's forged-envelope replays.
