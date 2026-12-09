# ADR-0003: ECDSA P-256 (ES256) over RFC 8785 canonical JSON

Status: accepted (Phase 0). **Amended by ADR-0016 (M1): per-tenant keys, CA intermediates and envelope tenant_id.**

## Context
Commands, update manifests and audit digests must be signed with a KMS/HSM-held key the backend never sees. The reference deployment is Azure (Key Vault) with AWS documented (D5).

## Decision
- Algorithm: ECDSA P-256 with SHA-256 (ES256). DER (RFC 3279) signature encoding.
- Payload: RFC 8785 JSON Canonicalization Scheme (JCS) of the envelope without the `signature` field. Implementation: `Rdc.Platform.Crypto.Jcs`, covered by RFC vectors in `JcsTests`.
- Every signature carries `key_id`. Agents pin the public key set delivered at enrollment; rotation publishes the new key before it signs (overlapping validity).
- KMS behind `IKms`. Phase 0 ships only `DevKms` (local throwaway key in `.local/`, refuses to run in Production).

## Alternatives
- Ed25519: smaller, faster, but **not supported by Azure Key Vault** keys; would force an HSM product change or software keys. Rejected.
- RSA-PSS: supported everywhere, but larger keys/signatures for no benefit.

## Consequences
- Agent (Phase 2) must ship the same JCS rules; the backend implementation and test vectors are the reference.
- Audit digests are verifiable offline with the published public key (`AuditDigestTests`).
