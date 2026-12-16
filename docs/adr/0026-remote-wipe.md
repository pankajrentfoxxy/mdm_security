# ADR-0026: Remote wipe

Status: accepted for test laptops (2026-12-16). Customer use waits for legal sign-off. Amends ADR-0006 (no wipe in the MVP).

## Context
The Recover plan promises a wipe. It is the one action that cannot be undone, so every check is repeated in more than one place.

## Decision
**Mechanism.** The agent (LocalSystem) calls the documented `MDM_RemoteWipe.doWipeProtectedMethod` through the WMI bridge.

| Option | Why (not) |
|---|---|
| `doWipeProtected` | Chosen. Cleans the internal drive and keeps trying after a power cycle. Microsoft warns that some device configurations may not boot afterwards. |
| `doWipe` | Not offered. Microsoft: "Clean Data set to No", and switching the laptop off gets around it. It would not protect customer data. |
| Microsoft Graph (Intune) | Later, for tenants that already use Intune. It needs their consent and an app registration. |
| BitLocker crypto-erase (destroy the key protectors) | Not used. It leaves Windows unusable, proves nothing to us, and goes against "never weaken BitLocker". |

Windows Home is not on Microsoft's list of supported editions: laptops need Pro, Enterprise or Education.

**Who.** A Security Admin requests; two Security Approvers other than the requester approve, each with a fresh MFA sign-in and the typed asset ID.
A database trigger enforces the two approvers as well.

**Purposes** are separate command types, each with a mandatory legal reference:

| Type | Laptop must be | Extra condition |
|---|---|---|
| `wipe_return_sanitisation` | Back in the vendor's hands | |
| `wipe_stolen` | On an active rental that discloses management | Lost mode (stolen) on for 72 hours, or an override reason both approvers see |
| `wipe_customer_requested` | On an active rental that discloses management | Final message on screen, then 5 minutes |

**Allow-list.** `Wipe:AllowedSerials` on the server lists the serial numbers that may be wiped. Empty (the default) means none; `*` means all and is
set only after legal sign-off.

**Allow wipe in the console** (added 2026-12-16 at the product owner's request, so the test lab does not need server access). Where the operator sets
`Wipe:ConsolePermits=true`, a Security Approver can allow one laptop on its device page: fresh MFA sign-in, typed asset ID, reason, audited. It lasts
7 days and only for the current enrollment. It approves nothing: the request and the two approvals stay. Default off; staging has it on. Production
keeps it off until legal sign-off.

**Checked again at delivery.** A wipe may wait up to 30 days for an offline laptop. When the laptop picks it up, the server repeats every check. If the
laptop was returned, dispatched, enrolled again or is no longer allowed, the wipe is cancelled and the agent is told not to run it. Turning
off Lost mode cancels a waiting `wipe_stolen`.

**The laptop checks too.** The agent refuses unless it is the installed LocalSystem service and the serial number in the signed order is its own.
An order runs at most once, also after a crash.

**Honest states.** `started` means Windows accepted the order, never "erased". Only a person other than the requester can set `verified`, with an
evidence reference. If the same installation still reports two hours after delivery, the console says it was not erased and refuses verification.

## Consequences
- An organisation needs at least three people with the right roles.
- A wipe does not create the wipe certificate. That still comes from decommissioning (ADR-0021), with its own evidence.
- The laptop may need Windows installed from USB after the wipe. Keep its BitLocker key and BIOS password until it is verified.
