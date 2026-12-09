# ADR-0007: Agent process model — LocalSystem service in Phase 1

Status: accepted (Phase 1). Revisit in Phase 4 hardening. **M2: split deferred again, see ADR-0020.**

## Context
The agent must create TPM/machine-store keys, write the LocalMachine certificate store, read the TPM and BitLocker WMI classes
(`root\cimv2\Security\*`, admin-only) and, from Phase 2, find the signed-in session to show the lock warning (`WTSQueryUserToken`
needs SYSTEM). A least-privilege virtual account (`NT SERVICE\RdcAgent`) can do none of these without extra grants.

## Decision
- Phase 1: `RdcAgent` runs as **LocalSystem**, auto-start, restart on failure ×3 (60 s), installed and shown openly by the MSI.
- It opens **no listening ports** and talks outbound HTTPS to one configured endpoint only.
- It changes no security setting: collectors are read-only (WMI queries, registry reads).
- A dev-only `--dev-user-scope` mode runs as the signed-in user (CurrentUser store, user key) for testing without admin.

## Alternatives
- Virtual account + LocalSystem helper over a named pipe: smaller attack surface, more moving parts. Deferred to Phase 4.
- Virtual account with granted rights: TPM/BitLocker WMI and session APIs still need SYSTEM.

## Consequences
- A bug in the agent runs with SYSTEM rights. Mitigations: tiny surface (no inbound ports, no command execution until Phase 2's
  signed-command validation), Authenticode-signed binaries, signed updates (Phase 4).
- Recorded as a deviation in the Phase 1 report.
