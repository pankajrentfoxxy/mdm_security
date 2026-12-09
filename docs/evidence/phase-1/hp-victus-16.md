# Phase 1 physical test — HP Victus 16 (dev laptop)

| Field | Value |
|---|---|
| Make / model | HP · Victus by HP Gaming Laptop 16-s0xxx |
| Serial | CND4****** (masked) |
| BIOS | Insyde F.29 |
| OS | Windows 11 Home Single Language, build 10.0.26300.10075 |
| TPM | Present, 2.0 (AMD firmware TPM) |
| Key protection recorded by RDC | `tpm` (Microsoft Platform Crypto Provider) |
| Install mode | **Dev user-scope** (`RdcAgent.exe --dev-user-scope`), not the MSI: the test shell had no admin rights |
| Transport | Real mTLS to Kestrel `https://localhost:5443` (client certificate in the TLS handshake) |
| Enrolled | 2026-12-09 04:30:05 UTC |
| First heartbeat | 2026-12-09 04:30:07 UTC |
| Inventory | received; TPM 2.0, Secure Boot enabled, BitLocker `unknown` (WMI needs admin in user-scope mode) |
| QC sign-off | 2026-12-09 04:30:58 UTC by the dev Operations user |
| Listening ports opened by the agent | 0 |
| Tester | Claude (automated run on the developer's laptop) |

What this proves: BIOS serial read via WMI matched the registered asset; a TPM-backed key was generated and never left the TPM;
the backend issued a certificate from the CSR; heartbeat and inventory passed the allow-list; QC moved the asset to `qc_passed`.

Still to do by a human: install the **MSI as LocalSystem** (elevated) on this HP, and repeat on one **Dell** and one **Lenovo**
using `docs/runbooks/physical-device-test.md`.
