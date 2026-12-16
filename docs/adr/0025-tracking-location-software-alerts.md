# ADR-0025: Tracking: Lost mode and location, software inventory, alert delivery, bulk tools

Status: accepted for build; **privacy and legal sign-off required before a tenant switches on location or software inventory**.
Supersedes the "Never collected: installed apps, location" line of ADR-0009 for the two cases below. Everything else in ADR-0009 stands.

## Context
Owners of laptop fleets expect to find a lost laptop, know what is installed, be told about problems without watching a console, and
load or export a fleet in one go. Our guardrails (disclosed, owner's devices only, no surveillance) set the limits.

## Decision
**Lost mode and location**
- Position is read only while Lost mode is on for that device. No other code path reads it.
- Turning it on needs: the tenant switch, the Recover plan, a customer contract that discloses management (devices with a customer), a
  category (lost or stolen; never payment or late return), a reason, and approval by a different person (Security Approver).
- The agent shows a banner naming who receives the location. The banner must be confirmed on screen, or nobody signed in, **before** the
  position is read. If it cannot be shown, no position is read and the console says so.
- Reported about every 15 minutes. Nothing is queued on the device: a position that cannot be sent is forgotten.
- If location is off in Windows, the agent reports that and changes nothing.
- The backend refuses positions once Lost mode has ended. It ends by hand (no approval), on reimage or decommission, when the contract
  changes, or when the tenant switch, plan or disclosure no longer allows it.
- Positions are visible to Security Admin and Security Approver only (`location_read`). Every view is audited. Deleted after 90 days.
- The console shows coordinates. A map opens on openstreetmap.org only when someone clicks, because that sends the position to a third party.

**Software inventory** is off by default. When on: name, version and publisher of programs installed for all users, from the uninstall
registry keys. Never per-user programs, usage or files. Switching it off deletes the lists; lists not renewed for 90 days are deleted.

**Alert delivery** goes to email (the platform's SMTP relay) or a webhook signed like our CRM events. Only public addresses are called
(checked at connect time, redirects refused). Same type and device: at most one message in 15 minutes. Eight attempts, then the channel
shows the failure. Delivery never queues a command.

**Bulk tools:** CSV import is all-or-nothing with a dry run; export needs a recent sign-in, is audited and never contains positions. The
security baseline only counts what devices report; "not known" is never counted as passing.

## Consequences
- Windows' own location service gives the position. Accuracy depends on Wi-Fi around the laptop and can be hundreds of metres.
- A reset laptop, or one with location switched off in Windows, cannot be located. We say so.
- The banner and the position reading still have to be proven on a real laptop: `docs/runbooks/lost-mode-test.md`.
- Not included: wipe, geofences, location history outside Lost mode, coarse IP location, SMS and WhatsApp.
