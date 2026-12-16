# Devisafe Everywhere: roadmap to launch (agreed plan, 2026-12-10)

Every phase goes through the same loop:
1. **Build.**
2. **Automated tests:** everything a computer can prove.
3. **Test on real hardware** (staging server + test laptop), using a written script with evidence: screenshots, tester, date, result.
4. **Phase report.**
5. **Your review.**
6. **"Start the next phase".**

Nothing is called "done" on real hardware unless it was run on real hardware.

## Who buys it (product view)
One platform, many paying organisations (tenants). Each sees only its own devices.

| Customer type | Example | What they get |
|---|---|---|
| **Vendor** (rental or lease) | RentFoxxy, other rental companies | Track devices at customers, Vendor Lock on non-payment or non-return, recovery cases, wipe on return |
| **Business** (owns its fleet) | A company with 50–5,000 employee laptops | Asset tracking (who has which laptop, health, BitLocker status), alerts, lock and wipe on lost, stolen or employee exit, audit for compliance |

The same plans apply to both:
- **Track:** inventory, health, alerts, audit.
- **Protect:** + lock, unlock codes, BitLocker and BIOS escrow.
- **Recover:** + wipe, Lost mode, location, evidence packs.

Guardrails that never change:
- Organisation-owned devices only. No personal or BYOD laptops.
- The agent is always disclosed to the user.
- Two people for lock and wipe.
- No automatic punishment from payment events.

Business tenants are new compared with the spec. ADR-0023 in Phase U will define their wording: "employee" instead of "customer", and "assigned user" instead of "contract".

## Phases

| # | Phase | What you will see at the end | Real-laptop test at the end |
|---|---|---|---|
| ✅ | M0–M3 | Multi-tenant core, tamper, updates, Vendor Lock (built) | — (runbooks written) |
| **U** | **UX overhaul + demo data** (~1.5 weeks) | Professional console: role-based home ("needs attention"), searchable device list with filters, device page in clear tabs (Overview, Security, Lock, Hardware, Activity), plain-language help, empty states, consistent design, light/dark, live demo data. Business customer type | — |
| **T1** | **Tracking** (built 2026-12-16, ADR-0025) | Lost mode with location, software inventory, alert email and webhooks, security baseline, CSV import and export. Moved forward from M4 and M5 | Banner and position on a real laptop (`runbooks/lost-mode-test.md`) |
| **S** | **Staging server + first real laptop** (~1 week) | Devisafe running on a cloud server with HTTPS, reachable from anywhere; a signed agent installer; a one-page "add a laptop" guide | **Test laptop:** enroll, heartbeat, hardware inventory, alerts (stop service, Defender off, BitLocker off), notices, session lock, BitLocker key escrow, update + rollback, uninstall alert |
| **M3-HW** | **Vendor Lock on real hardware** (~3 days, inside S or right after) | Lock-screen tile enabled for the tested model | Lock, reboot, Safe Mode, offline unlock code, wrong codes and back-off, check-in deadline, kill switch, user files unchanged (17-step script) |
| **M4** | **SaaS: sign-up, plans, billing, channels** (~3 weeks) | A new company signs up, passes KYC, picks a plan (Razorpay), adds devices by MSI/CSV/API, gets SMS/WhatsApp alerts (email and webhook: done in T1). Operator console. Tray app on the laptop | New tenant from sign-up to an enrolled test laptop in under 30 minutes; plan gating; suspension freezes commands |
| **M5** | **Lost mode, location, wipe, disputes** (~3 weeks) | Geofence alerts (Lost mode and location: built in T1), **remote wipe** (built 2026-12-16 for listed test laptops, ADR-0026), customer portal (QR) for disputes, evidence pack PDF | **Wipe** on a dedicated test laptop with independent verification; location only when Lost mode is on |
| **M6** | **DeviceSure link** (~2 weeks) | Single sign-on with DeviceSure, QC events close returns, passport parts become the baseline | Return → QC → release flow on a test laptop |
| **M7** | **Scale, security, launch prep** (~3 weeks) | Load test (20,000 simulated devices, 50 tenants), threat model v2, pen-test support, all runbooks, legal pack | Pilot: RentFoxxy 50 devices + 2 vendors × 10 devices |
| **P** | **Production + go-live** | Production servers (India region), backups, monitoring, on-call; the go-live checklist signed | Pilot devices moved to production |

**Moved forward on purpose:** the staging server and real-laptop testing now come **right after Phase U**, not at the end. Testing on real
hardware early finds problems while they are cheap to fix. From Phase S onwards, every phase is tested on the staging server and the test
laptops.

## What I need from you, and when

| When | Item | Why |
|---|---|---|
| Before Phase S | **1–2 spare test laptops.** Windows 11 **Pro**, ideally Dell, HP or Lenovo models you rent out. They must be ones nobody works on: they get installed, locked and later wiped | Real-hardware tests |
| Before Phase S | **Cloud account** (recommended: Azure, Central India) and a **domain**, for example `devisafe.in`, with staging at `staging.devisafe.in` | Staging server. Estimated cost: one small VM + managed Postgres. I'll give the exact sizing before you buy |
| Before Phase S | **Code-signing certificate** (OV or EV) | Windows trusts the installer; needed for the lock-screen tile in production |
| Phase S (optional) | A Hyper-V PC (`runbooks/vm-host.md`) | Fast repeatable tests with snapshots. The spare laptops can replace it at first |
| Before M4 | SMS/WhatsApp provider choice, a Razorpay **test** account, and the person at RentFoxxy who reviews KYC | Channels, billing, onboarding |
| Before M5 | A laptop you are happy to **wipe completely** | Wipe proof |
| Before M7 | Legal reviewer (terms of service, privacy/DPDP, vendor contract, lock wording), plus 2 pilot vendors | Go-live gates |

## The go-live gates (from the spec, unchanged)
- No open critical or high pen-test findings.
- Zero cross-tenant access.
- No unapproved lock, wipe or release in the pilot.
- Lock proven on every pilot model, including offline and Safe Mode.
- Wipe proven with independent verification.
- Legal review complete.
- Lock-incident and wrongful-lock runbooks rehearsed.
- Founder or CTO sign-off.
