# ADR-0004: Device key protection — TPM 2.0 first, DPAPI-protected software key fallback

Status: accepted (Phase 0); implemented in Phase 1

## Context
The fleet mixes TPM 2.0, TPM 1.2 and no-TPM refurbished units (D3). Each device needs an X.509 client certificate for mTLS whose private key cannot simply be copied to another machine.

## Decision
- TPM 2.0 present: generate the key in the **Microsoft Platform Crypto Provider** (non-exportable, TPM-bound). `key_protection = tpm`.
- Otherwise: non-exportable CNG key in the **machine** key store (Microsoft Software Key Storage Provider, protected by DPAPI machine scope). `key_protection = software_dpapi`.
- The level is recorded per enrollment and shown in the UI; it is never upgraded silently.
- TPM 1.2 is treated as "no TPM" (no Platform Crypto Provider support for key creation on 1.2).

## Alternatives
- Software keys everywhere: simpler, weaker. Rejected where TPM 2.0 exists.
- Require TPM 2.0: would exclude part of the refurbished fleet. Rejected.

## Consequences
- A local administrator on a `software_dpapi` device can in principle extract the key. Mitigations: certificate bound to the serial/asset at enrollment, wrong-device checks, anomaly alerts. Documented in the threat model.
- Clean OS reinstall or SSD replacement destroys the key: the device must be re-enrolled. Expected, documented, never claimed otherwise.
