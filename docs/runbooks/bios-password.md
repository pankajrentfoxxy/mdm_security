# BIOS supervisor password (technician, at provisioning)

The agent never sets firmware passwords. A technician sets one with the OEM's own tool, and the password is escrowed in Devisafe Everywhere.

1. Device page → *Escrowed secrets* → **New BIOS password…**. Choose the OEM and give a reason. This needs a Security Approver and MFA.
   The 16-character password is shown once. It replaces any earlier BIOS password record for this device.
2. Set it as the **supervisor/administrator** password (not a power-on password, which would block the customer's normal start):
   - **Dell:** Dell Command | Configure, `cctk --setuppwd=<password>`. Or in the BIOS: *Security → Admin Password*.
   - **HP:** HP BIOS Configuration Utility, `BiosConfigUtility64.exe /npwdfile:"<file>"`, with the file made by `HPQPswd.exe`. Or in the BIOS: *Security → Create BIOS Administrator Password*.
   - **Lenovo:** Think BIOS Config Tool, or in the BIOS: *Security → Password → Supervisor Password*.
3. Where the model offers it, set boot from USB or network to need the supervisor password (this stops casual reinstalls). Options differ by model, so record what was set. Leave Secure Boot **on**.
4. Record "BIOS password set" in the QC checklist.

**Changing it later:** generate a new one (step 1), then reveal the previous one (*Reveal…*, audited) to authorise the change in the OEM tool.
**On return or decommission:** remove it before resale (OEM tool, using the revealed password), then decommission as usual.
