# Physical lock test (human run)

Proves on a real laptop: a lock is delivered only after approval by a second person, the user sees the 60-second warning, Windows
locks normally, the user unlocks with their own sign-in, and RDC shows success only after the signed result. **This locks the screen
of the machine you run it on.**

Prerequisites: the local dev stack, API and admin UI (`local-dev.md`). The laptop is enrolled through the dev user-scope agent and is QC-passed.

1. **Roles.** As `dev-platform-admin`, grant:
   - `dev-security-admin` → `security_admin` (requester)
   - `dev-security-approver` → `security_approver` (approver)
   - `dev-operator` → `operations`

   Each client signs in once first, so that its user exists.
2. **Customer consent (interim API entry until the CRM sync).** As `dev-operator`:
   - `POST /v1/customers` with `{"erp_customer_id":"C-PILOT-1","name":"Pilot Customer","management_model":"rdc_only","support_contact":null,"reason":"pilot lock test customer"}`
   - `POST /v1/customers/{id}/contracts` with `{"erp_contract_id":"K-PILOT-1","status":"active","start_date":null,"end_date":null,"lock_allowed":null,"notices_allowed":null,"reason":"pilot lock test contract"}`
   - As `dev-security-approver` (step-up): `PUT /v1/customers/{id}/flags` with `{"management_disclosed":true,"notices_allowed":true,"lock_allowed":true,"reason":"pilot consent signed"}`
   - As `dev-operator`: `POST /v1/devices/{device_id}/assignments` with `{"contract_id":"…","reason":"dispatched for lock test"}`
3. **Agent.** Start `RdcSessionHost.exe` from `agent/src/Rdc.Agent.SessionHost/bin/Debug/net10.0-windows/win-x64/`. Then start
   `RdcAgent.exe --dev-user-scope --endpoint https://localhost:5443/ --insecure-dev-tls`. The log must show
   `Session host connected from Windows session N`. In the installed service, the host is started on demand instead.
4. **Request.** In the UI, sign in as `dev-security-admin` → *Devices* → the laptop → *Request command…* → *session lock*. Enter a reason,
   tick the acknowledgement, then *Request lock*. State: *Awaiting approval*. Note the correlation ID.
5. **Self-approval is refused.** In *Command Center* the requester sees "you cannot approve your own request".
6. **Approve.** Sign in as `dev-security-approver`, open the command and choose *Approve* (re-authenticate if asked).
   The state moves to *Queued*, then *Delivered — waiting for the signed result* within seconds.
7. **On the laptop:** the warning "Your administrator has requested this device be locked. Save your work." appears with a 60-second
   countdown. When it reaches zero (or on *Lock now*), Windows shows the normal lock screen.
8. **Unlock** with your usual PIN or password. Nothing else changed: check Defender, BitLocker and Secure Boot.
9. **Evidence.** The command shows *Executed (signed result received)* with separate receipt and result times. Record the following
   in `docs/evidence/phase-2/`:
   - the transitions
   - the correlation ID
   - a photo of the warning
   - the receipt-to-result interval
10. **Already locked.** Lock the laptop yourself (Win+L) and repeat steps 4–6. The result must be `session_already_locked`.
11. **Offline, then reconnect.** Stop the agent, then request and approve a lock. It must stay *Queued* and say "queued until the device
    reconnects or the command expires at …". Restart the agent: the lock arrives. Repeat with the agent off past expiry: the command
    expires and is never delivered.
