# Phase U report: a professional console, live demo data and the Business customer type

## Built

### The console, redesigned
Screenshots are in `docs/evidence/phase-u/`.

- **Look and feel:**
  - One design system, defined in `main.tsx` theme, `tokens.css` and `ui.tsx`.
  - The Plus Jakarta Sans typeface, rounded cards and Tabler icons.
  - Consistent page headers that explain each page in one sentence.
  - Status labels pair an icon with a word, never colour alone.
  - Empty states that say what to do next.
  - Light and dark mode, remembered per browser. A dark-mode logo variant was added.
- **Shell:**
  - Navigation is grouped into Devices, Actions, Settings and Platform, and shows only the pages your roles allow.
  - A device search in the header, an organisation switcher, a light/dark toggle and a user menu.
  - Real URLs: every page and every device tab can be bookmarked and shared, for example `/devices/<id>/security`.
- **Sign-in:** a split layout with a brand panel and a short explanation of what the product does.
- **Home ("needs attention"):**
  - Greets the user and shows their roles.
  - Four headline numbers, each a link to the filtered list.
  - Urgent open alerts.
  - Requests waiting for *your* approval (never your own).
  - Devices silent for over 24 hours.
  - Quick actions.
- **Devices list:**
  - Search by asset ID, serial number or model; model search is new on the server.
  - Filter by reporting status (counts shown) and by stage.
  - Clickable rows that show make and model, and "Show more" paging.
- **Device page:**
  - A header with the device's status, open alerts and who has it, plus the two main actions.
  - Six tabs:
    - **Overview:** 48-hour report chart, the device right now, who has it, device identity.
    - **Security:** protection checklist with a "why it matters" line for each item, and escrowed secrets.
    - **Lock and recovery**
    - **Hardware:** inventory and the parts baseline.
    - **Activity:** this device's alerts and commands.
    - **Lifecycle**
- **Alerts:**
  - Every alert type has a plain title and a "what to do next" line (`alertText.ts`).
  - The device's asset ID is shown and links to the device.
  - Actions are labelled "I'm on it" and "Resolve".
- **Commands and approvals:**
  - Plain command names, for example "Refresh hardware details".
  - Delivery numbers in words: "typical" and "slowest 5%".
  - The asset ID on every row.
- **Plain language everywhere:**
  - Stages read "Setting up", "Ready to hand over", "Being reset" and "Retired".
  - Reporting reads "Missed reports" and "Silent 24 h+".
  - Values read "Plugged in", "Wi-Fi" and "Devisafe Everywhere only", not raw codes.
  - Fleet overview no longer says "stale", "heartbeat" or "p50/p95".

### Business customer type (ADR-0023)
- **New setting:** `tenants.customer_type` is either `vendor` or `business`, enforced by a check constraint.
  - An operator chooses it when creating a tenant: "Rents or leases laptops to others" or "Protects its own staff laptops".
  - It is audited and returned in `/v1/me`.
- **Business wording:** the console says employee, assignment, "Assigned", "Available" and "Asset tag".
- **Wording only:** nothing about permissions, approvals or guardrails changes.
- **Device branding:**
  - The notice window on the laptop now shows the managing organisation's name ("This laptop is managed by …"). It comes from a new
    `vendor_name` field in the signed notice, which the server fills in.
  - "RentFoxxy" was removed from every tenant-neutral text: the QC test notice, the default support text, the API title and the duplicate
    asset message.

### Live demo data (`rdc-sim --demo`)
- Everything goes through the real APIs:
  - the admin API
  - HMAC-signed CRM events
  - mTLS agent calls, with commands executed by the agent's own validator and signed receipts
- What it creates:
  - 6 fictional customer companies with contracts.
  - 36 Dell, HP and Lenovo laptops with realistic models, processors, disks and BIOS versions: 26 with customers, 8 being set up, 2 not yet
    set up.
  - 5 genuine problems that raise real alerts: BitLocker off (2), Defender off, a swapped memory module and a worn battery.
  - 6 completed commands.
  - 1 overdue reference from the CRM.
  - Everyday roles for the two test users, granted through the audited API.
- The laptops report every ~10 minutes, like the real agent, and three of them stop reporting.
- How to run it: `docs/runbooks/local-demo.md`.
- `npm run screenshots` re-takes the review screenshots (Playwright with Edge).

### A real bug found by the demo, fixed
- **Bug:** M2 added `offline_alert_days` with a database default of **0**. Tenants seeded before M2 (RentFoxxy included) therefore raised
  "agent missing / offline too long" on every sweep, for every laptop.
  - On the demo this showed 39 false alerts instead of 5.
- **Fix, in the Phase U migration:**
  - Existing zeros are set to 3.
  - The default is now 3.
  - A check constraint enforces 1–90 days.
- **Regression test:** `Seeded_tenants_have_a_real_offline_alert_threshold`.

## Verified

| Check | Result |
|---|---|
| Backend build | 0 warnings |
| Unit / Architecture | pass / pass |
| Integration (incl. cross-tenant 404 sweep, new business-type and threshold tests, notice `vendor_name`) | pass (after regenerating the OpenAPI spec for the renamed title) |
| OpenAPI checked-in spec matches code | pass |
| Agent tests | 46/46 |
| Admin UI typecheck, unit tests, production build | pass, 3/3, pass |
| Demo seeder against the local stack | 36 devices, 26 assignments, exactly 5 open alerts after two sweeps, 6 commands executed |
| Visual QA (light and dark, 20 pages and tabs) | reviewed. Fixed: chart text size, dark-mode logo, truncated alert status, wrapping asset IDs, RAM shown as 17 GB, duplicated "customer" label, grammar |

Not verified: the notice window change on a real laptop. It needs the test laptop in Phase S, and nothing was installed on this computer.

## Assumptions and superseded ADRs
- ADR-0023 (new): Business customer type (wording only) and per-tenant device branding. It amends the RDC-006 branding of the notice window.
- ASSUMPTIONS U-1 to U-5:
  - U-1: wording-only difference.
  - U-2: employees go through the CRM events.
  - U-3: the notice shows the tenant's display name.
  - U-4: times are shown in IST for every tenant.
  - U-5: the demo is for local and staging use only.

## Deviations
- **No Business demo tenant to sign into locally.** The dev sign-in service maps only to the RentFoxxy tenant.
  - The demo data therefore lives in RentFoxxy (vendor wording).
  - The business wording is covered by a test and by choosing "Protects its own staff laptops" when creating a tenant.
  - On staging (Phase S) we can create a real Business tenant and sign in to it.
- **The demo recreated the local dev database** (a backup of the previous one was kept outside the repo). It contained only earlier simulated
  devices.

## Risks and questions
1. **Time zone.** The console shows IST for everyone. Fine for India, but a per-tenant time zone is needed before selling abroad (M4).
2. **Customer type is fixed at creation.** A tenant cannot switch it; an operator would need a database update. Should operators be able to
   change it?
3. **Bundle size.** The production build warns that the main script is over 500 kB. It loads fine locally. Splitting it by page is a small M7
   item.

## Next phase plan: Phase S (staging server and the first real test laptop)
Per `docs/roadmap.md`:
1. **Server:** one cloud VM running Docker Compose, with HTTPS from a real domain and certificate, and a separate agent endpoint with mTLS.
   Secrets live only on the server.
2. **Release build:** a signed agent installer from CI (needs the code-signing certificate), with staging URLs baked into the MSI properties.
3. **Seed staging:**
   - A RentFoxxy (vendor) tenant and a Business tenant.
   - Real sign-in through built-in accounts with an authenticator.
   - The demo seeder, optionally.
4. **"Add a laptop" guide:** one page for whoever installs the test laptop.
5. **Real-laptop tests:**
   - enroll
   - reports
   - hardware inventory
   - alerts: stop the service, Defender off, BitLocker off
   - notices, including the new organisation branding
   - session lock
   - BitLocker key escrow
   - update and rollback
   - uninstall alert
6. **What I need from you:**
   - Which cloud provider and region to use.
   - A domain or subdomain.
   - The code-signing certificate, or approval to use test signing on staging only.
   - A spare test laptop that can be wiped.

Waiting for "start the next phase".
