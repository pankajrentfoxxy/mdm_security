# Data inventory and DPDP Act notes

**DRAFT — requires legal review.** Nothing here is legal advice.

## Principles
RDC is an asset-protection and IT-security tool for company-owned rental laptops. It is not a surveillance tool. All management is disclosed to the customer. Collection is limited to an explicit allow-list; the backend rejects anything else.

## What is collected

| Data | Source | Purpose | Personal data? | Retention (default) |
|---|---|---|---|---|
| Asset ID, serial, manufacturer, model, BIOS version, TPM/Secure Boot state, CPU, RAM, disk model/size | Agent inventory | Asset identity, compatibility, security posture | No (device data) | Life of asset + 3 years |
| BitLocker on/off per fixed volume, domain/Entra join state, MDM enrolled (yes/no) | Agent inventory | Security posture, coexistence with customer IT (read-only) | No | Latest + changes |
| "Logged-on user present" (yes/no only) | Agent inventory | Lock safety (no user → no lock) | No (no identity) | Latest + changes |
| Component serials and models: disks (with bus and Windows health), memory modules, batteries (design/full-charge capacity, cycles), baseboard (M2, ADR-0018) | Agent inventory v2 | Detect swapped or removed parts on a rental asset | No (device data) | Latest + changes; baseline for the life of the asset |
| Network adapter ids: HMAC-SHA256 of the MAC keyed with the device id; **the MAC is never sent** | Agent inventory v2 | Detect a replaced network card | Pseudonymous: the key (device id) is known to the backend, so a MAC could be recovered by brute force over the vendor prefix. Treat as device data under access control | Latest + changes |
| Security posture: Defender real-time on/off, firewall on/off, last Windows update date, last boot, Safe Mode yes/no, "signed-in user is a local admin" (yes/no only, never the name) | Agent inventory v2 | Security posture alerts | No (no identity) | Latest + changes |
| Tamper events: service stopped, watchdog restart, Safe Mode boot, agent uninstalled, update outcome (codes only) | Agent (signed) | Asset protection | No | As security events (≥ 3 years with audit) |
| Agent version, OS edition/build, uptime, power source/battery %, network type (wired/Wi-Fi/none), service health, policy version, local clock | Agent heartbeat | Presence, health, support | No | 90 days hot, then archive |
| Customer name, support contact, contract references, overdue-case reference | CRM | Policy checks (flags), support | Yes (business contact) | Contract + legal period |
| Notices shown: rendered text, template version, shown and dismissed times | Backend / agent signed results | Proof of what was shown and when | Contains customer name if the template uses it | Contract + legal period |
| CRM sync messages (inbox/outbox payloads: asset, serial, customer name, sales order, overdue case reference) | CRM / backend | Sync, replay, dispute evidence | Business contact names | 1 year (proposed) |
| RDC staff: IdP subject, email, display name, roles, sign-in times, IP | OIDC / API | Access control, audit | Yes (employees) | Audit ≥ 3 years |
| BitLocker recovery passwords (M3) | Agent → backend (mTLS) | Vendor recovers its own encrypted laptop (repair, forgotten PIN, return) | Secret; unlocks the disk | Wrapped by tenant KMS key; until decommission + retention; reveal is step-up and audited |
| BIOS supervisor passwords (M3) | Backend (generated) | Firmware protection of vendor-owned laptops | Secret | Wrapped by tenant KMS key; superseded on regeneration; reveal audited |
| Vendor Lock records and unlock-code metadata (M3) | Backend | Restricting an unpaid, unreturned, lost or stolen laptop; dispute evidence | Reason and evidence reference; staff ids. Codes are never stored | Same as commands |
| Device unlock key K_dev (M3) | Backend derives, agent keeps (DPAPI) | Checking offline unlock codes | Secret per device | Derived, not stored on the server; on the device until uninstall |
| Precise location: latitude, longitude, accuracy, time (ADR-0025) | Agent, **only in Lost mode**: reported lost or stolen, approved by a second person, banner on screen | Finding a lost or stolen laptop | **Yes** (may show where a person is) | 90 days; every view audited; off unless the tenant switches it on |
| Installed software: name, version, publisher, for programs installed for all users (ADR-0025) | Agent | Finding old or unwanted versions | Low | Latest list only; deleted when switched off or not renewed for 90 days; off by default |
| Wipe records: purpose, legal reference, approvers, verification evidence reference (ADR-0026) | Backend | Proof that a wipe was lawful and done | Staff ids; the reference may point to a police or customer document (never stored here) | Same as commands |
| Alert recipients: email addresses and webhook addresses (ADR-0025) | Tenant admin | Sending alerts | Business contact | Until removed on request; the message names the device and alert type only |
| Audit events | Backend | Accountability, dispute evidence | May contain staff identifiers | ≥ 3 years, immutable |

## Never collected (enforced by allow-list and code review)
Screenshots, keystrokes, clipboard, browser history/data, file names or contents, programs installed for one user only, app usage, user names on the device, webcam/microphone, location outside Lost mode, IP geolocation, SSIDs, MAC addresses (only keyed hashes, see above), user activity.

## Hosting and residency
India region by default (Azure Central India / AWS ap-south-1). Backups and immutable archives in the same region.

## Deletion
- Device data: deleted or anonymised after decommission + retention period (job to be built before go-live; Phase 5).
- Audit data: never deleted within retention; it is evidence. After retention, deletion is a manual, legally approved, audited procedure.

## Open items for legal
- Lawful basis and notice wording for customer staff using rented laptops (disclosure text, Phase 5).
- Retention periods above are defaults to confirm.

- ADR-0025: sign off the Lost mode banner, the location and software wording in the device disclosure, and the 90-day location period, before
  any tenant switches them on. Email relay and webhook targets may be outside India: confirm the transfer position.
