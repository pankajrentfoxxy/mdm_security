# ADR-0010: Signed command envelope, agent validation and signed acknowledgements

Status: accepted (Phase 2). **Amended by ADR-0016 (M1): per-tenant keys, CA intermediates and envelope tenant_id.**

## Context
The backend must never be able to make a laptop do something it was not signed to do, and must never show success it did not receive
from the device. Delivery is at-least-once (ADR-0005), so the agent must execute each command at most once.

## Decision
**Envelope.** On APPROVED the backend builds and signs, through `IKms` (`KeyPurpose.CommandSigning`, ES256 DER):

```
{ command_id, correlation_id, device_id, cert_thumbprint, type, payload, policy_version, issued_at, expires_at, nonce, key_id, signature }
```

The signature covers the RFC 8785 JCS of every other field. Timestamps are whole-second UTC (`yyyy-MM-ddTHH:mm:ssZ`); `nonce` is 128 random bits.
The agent compiles the backend's `Jcs.cs` (linked source), so there is one implementation.

**Agent checks, in this order** (`Rdc.Agent.Core.CommandValidator`). Nothing from an envelope is trusted until its signature verifies.
1. `key_id` is a pinned key (from enrollment) that is valid now, and the signature verifies → else `signature_mismatch`.
2. `device_id` and `cert_thumbprint` are this device's → else `wrong_device_rejected`.
3. `issued_at` is no more than 5 min in the agent's future → else `clock_skew`.
4. `expires_at` is in the future → else `expired_rejected`.
5. `command_id` and `nonce` are not in the persisted journal → else `replay_rejected`.
6. `type` is in the MVP catalogue → else `unknown_type_rejected`.
7. `policy_version` ≥ the policy version the agent has applied → else `stale_policy_rejected`.

Every refusal is reported to `POST /v1/security-events`, signed by the device key. A validly signed refusal fails the command
(`agent_rejected`) so it is not redelivered for ever. An unsigned or invalid claim changes nothing and raises its own `signature_mismatch`.

**At most once.** The agent writes the command to its journal before the receipt is sent. It sends a signed **receipt** next, and
executes only if the backend accepts it (QUEUED → DELIVERED). A 409 means the command was cancelled or expired, so the agent does not
execute it. After execution it stores a signed **result**, re-sends it until acknowledged, and the backend stores the first one
(DELIVERED → EXECUTED | FAILED). A re-delivered command that already has a journal entry is never executed again. Journal entries
are kept until one day after expiry, beyond which the expiry check refuses the command anyway.

**Policy version** is a global epoch. Every policy publish or retire takes the next one, under an advisory lock, so it only grows.
Heartbeats report it to the agent.

**Separate timestamps.** `delivered_at` is the receipt, `executed_at` is the agent's result time, and `acked_at` is when the result was stored.
The UI shows success only for EXECUTED.

## Consequences
- Publishing a policy invalidates commands signed before it: they fail on the device with `stale_policy_rejected` and have to be requested again.
  This is intended (a "disable lock" policy must win over an already-queued lock), but operators should expect it.
- If the agent crashes mid-execution, the command is not retried. It ends `expired` with `no_result_before_expiry`.
- Signing happens at approval. If the certificate rotates between approval and delivery, the agent refuses the command (`wrong_device_rejected`),
  and it is requested again.
