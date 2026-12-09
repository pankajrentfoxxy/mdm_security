# Devisafe Everywhere: brand

**Devisafe Everywhere** is the vendor-facing name of the platform (code name RDC). It protects vendor-owned laptops: tracking, alerts, Vendor Lock, recovery and wipe under auditable rules. The plan is to move it under **DeviceSure** (RentFoxxy's QC and certification platform) later, so the brand is built as a member of the DeviceSure family. When the merge comes it is a relabel ("Devisafe Everywhere by DeviceSure" → "DeviceSure Protect", if the founder chooses), not a redesign.

Preview: open `preview.html` in a browser. Files: `logo/`, `tokens.css`, `voice.md`.

## Brand architecture
| Now | After the DeviceSure merge (Stage 3) |
|---|---|
| **Devisafe Everywhere**, endorsed **"by DeviceSure"** wherever both products appear (sign-in, portal footer, emails) | Option A: keep "Devisafe Everywhere" as the protection product inside DeviceSure. Option B: "DeviceSure Protect". Founder decides; assets support both |
| Vendor branding goes **first** on customer surfaces (lock tile, disclosure, notices); Devisafe Everywhere appears only as "Managed with Devisafe Everywhere" | Same |

Vendor first, platform second: the customer's relationship is with their vendor, never with us.

## Logo
| File | Use |
|---|---|
| `logo/devisafe-logo.svg` | Primary horizontal lockup (console header, emails, docs) |
| `logo/devisafe-logo-endorsed.svg` | With "by devicesure" (sign-in page, marketing, shared portal) |
| `logo/devisafe-mark.svg` | App icon, avatar, small spaces |
| `logo/devisafe-mark-mono.svg` | One colour (`currentColor`): tray icon, sign-in tile footer, print, fax |
| `logo/favicon.svg` | Favicon (heavier strokes for 16–32 px) |

**The mark** is a shield-shaped "D" (for Devisafe) in DeviceSure teal with a white **keyhole** for protection. An orange **orbit** passes behind the shield and back in front of it, with a small satellite dot: protection that goes wherever the device goes, which is the "Everywhere". The orange is DeviceSure's, for the family tie; the mark deliberately has no flame points, which belong to the DeviceSure mark. The pair reads as related but distinct.

**The wordmark** is lowercase Plus Jakarta Sans 700: "devi" in teal, "safe" in ink, with **EVERYWHERE** below in spaced capitals (teal 800). "devi" echoes "**devi**ce**sure**" without the two being confused at a glance. In running text write **Devisafe Everywhere**; "Devisafe" alone is fine after first use. The SVGs use live text, so convert the text to outlines before any print or app-store use. (Plus Jakarta Sans is licensed under the SIL Open Font License.)

**Rules:**
- **Clear space:** keep at least the keyhole's width around the logo.
- **Minimum size:** 16 px tall for the mark (use the favicon), 24 px tall for the lockup.
- **On dark backgrounds** use the mono mark in white, or the full-colour mark on ink `#0B2A30`.
- **Never:** recolour the teal and orange, put the logo on a busy photo, add effects, or pair it with the words "unbreakable", "tamper-proof" or "cannot be bypassed".

## Colour
Tokens are in `tokens.css`; the palette is shared with DeviceSure. The contrast ratios below were checked against WCAG:

| Token | Hex | Use | Contrast |
|---|---|---|---|
| Teal 500 | `#00B3C2` | Logo and large graphics only | 2.6:1 on white: **not for text** |
| Teal 800 | `#00727C` | Primary buttons (white text), links, active nav | 5.7:1 |
| Orange 500 | `#F15A22` | Logo orbit, large highlights | 3.4:1: **not for text** |
| Orange 700 | `#C2410C` | Attention text and accents | 5.2:1 |
| Ink | `#0B2A30` | Headings, dark surfaces (lock tile, operator header) | — |
| Text / Muted | `#12212A` / `#5B6D74` | Body / secondary | 16.4:1 / 5.4:1 |
| Pass / Warn / Fail | `#1F7A4D` / `#9A6B00` / `#B42318` | Status only, always with an icon and a label | ≥ 4.5:1 |

**Operator console:** the header turns ink-dark with an orange "Operator" badge, so platform staff always know they are acting outside a tenant.

**Restricted, warning and danger states** use calm ink surfaces, not red screens. Red is reserved for destructive buttons (wipe) and failure status.

## Type
- **Font:** Plus Jakarta Sans (400, 600, 700). Segoe UI is the Windows fallback, used by the agent windows and the credential provider tile, where web fonts are unavailable.
- **Monospace:** for unlock codes and ids. Show codes in groups: `482 913 · 0571 · 6`.
- **Sizes:** body 14 px in the console, 16 px on customer surfaces and the portal. Line height 1.5.

## Applying it (M1)
- **Admin UI:**
  - The Mantine theme maps `primaryColor` to a 10-step teal scale centred on Teal 800, uses radius 12, and sets `fontFamily` from the tokens.
  - The header shows the logo. The page title is "Devisafe Everywhere". The favicon is `favicon.svg`.
  - The platform display name comes from config (F1: no code rename).
- **Agent and credential provider:** use the mono mark plus the tenant's own logo and colours (tenant branding, M4).
- **Emails and SMS:** sent from the vendor's name, with "Managed with Devisafe Everywhere" in the footer.

## Voice
See `voice.md`: factual, calm, never threatening, always a way out, and honest about limits.
