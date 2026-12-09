# Runbook: break-glass access

Use this only when normal role holders cannot act during an incident. See ADR-0014.

## Prerequisites
- **Accounts.** The break-glass IdP accounts exist, need MFA, and are listed in `Identity:BreakGlassAccounts`.
- **Credentials.** They are held by RentFoxxy security, split between two custodians, and never stored in RDC or this repo.
- **Approvers.** Two different RDC admins with `roles_manage` are available.

## Activate
1. **Admin A requests it.** Open Users and Roles, then Break-glass, then **Request activation**. Choose the account and only the roles needed, and give a reason with the incident reference. Step-up MFA is required.
2. **Admin B approves it.** Admin B opens the same screen, checks the reason, and selects **Approve**. Admin A cannot approve their own request.
3. **Security is told.** A critical `break_glass_enabled` security event is raised. Security confirms the incident.
4. **The custodian signs in.** The custodian signs in with the break-glass account. Its roles last 4 hours.

## During
- Every action is audited with `break_glass = true`.
- All normal rules still apply: independent approval of sensitive commands, consent flags, and no wipe.

## End
- Select **End** as soon as the work is done; otherwise access expires after 4 hours.
- Rotate the account's IdP credentials.

## Review (within 2 working days)
1. **Export the window.** In Audit Explorer, export the activation window with the reason "break-glass review <incident>". The export is itself logged.
2. **Check every action** against the incident. Record the findings in the incident ticket.
3. **Close the incident.** Confirm the activation shows `ended` or `expired`.
