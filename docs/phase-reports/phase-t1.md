# Phase T1 report: tracking

## Built (ADR-0025)
| Area | What you get |
|---|---|
| Lost mode and location | Turn on with two people, banner on the laptop, position about every 15 minutes, locate now, turn off. Every view audited, 90-day deletion |
| Software inventory | Per device and across the fleet ("which laptops have this version?"). Off by default |
| Alert delivery | Email and signed webhooks, severity filter, test button, retry and failure state |
| Security baseline | Encryption, Defender, firewall, Secure Boot, supported Windows, recent update; counted for the whole fleet |
| Bulk tools | CSV import with a dry run, audited CSV export |

Fixed on the way: a vulnerable transitive package that had kept CI red since 10 December, and command failure codes the backend refused, which
left the command "delivered" forever.

## Proven by automated checks
Backend, agent and console test suites, plus `admin-ui/scripts/check-tracking.mjs`: a real browser against the local API and simulated
laptops, from switching location on to seeing and ending it.

## Not proven yet
- Banner, Windows location and software list on a real installed laptop: `docs/runbooks/lost-mode-test.md`.
- Everything still open from earlier phases: agent install, update and rollback, Vendor Lock on real hardware.
- Alert email through a real mail server. Set `SMTP_HOST`, `SMTP_USER`, `SMTP_PASSWORD` and `SMTP_FROM` on the server first.

## Needs a person
- Privacy and legal sign-off before any tenant switches on location or software inventory.
- Remote wipe was left out on purpose: it needs the legal record, a laptop that may be erased and a proven lock first (M5).
