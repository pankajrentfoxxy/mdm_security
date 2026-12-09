# VM test host (recommendation, M3)

The VM runbooks (`vm-tamper-test.md`, `update-rollback-test.md`, `vm-vendor-lock-test.md`) install services and a credential provider. They
must never run on a working laptop. Recommended setup:

- **Primary:** one dedicated Windows 11 Pro (or Server 2022) PC with Hyper-V.
  - At least 8 cores, 32 GB RAM and a 1 TB SSD.
  - Generation 2 VMs with **vTPM and Secure Boot**: the same TPM, BitLocker and Secure Boot code paths as real laptops.
  - Checkpoints (revert in seconds after a lock test).
  - The Hyper-V console sees the lock screen, sign-in and Safe Mode, which remote desktop does not.
  - A spare desktop with VT-x/AMD-V and enough RAM will do.
- **Fallback:** an Azure *Trusted Launch* VM (vTPM and Secure Boot) with the serial console. This is pay-per-hour, but the lock-screen and Safe
  Mode checks are harder to see.
- Windows 11 **Home** (the current laptop) has no Hyper-V, so it cannot be the host.
- A VM does not replace **pilot laptops**: one each of the Dell, HP and Lenovo models in the fleet, for BIOS passwords, OEM firmware, and real
  BitLocker with TPM+PIN.

Who runs it: any RentFoxxy technician, following the runbook steps exactly, with a second person as witness for the Vendor Lock run. Results go
in `docs/evidence/mN/`.
