# Command result and failure codes

Stable codes on `commands.result_code`, as signed by the agent (`shared/protocol/command-result.v1.schema.json`) or set by the backend.
Codes never change meaning; new codes may be added.

## From the agent (signed result)
| Code | Outcome | Meaning |
|---|---|---|
| `ok` | executed | Done. For `session_lock`: the 60-second warning was shown and Windows locked normally. |
| `user_not_logged_on` | failed | No user is signed in on the console session, so there was nothing to lock. |
| `session_already_locked` | failed | The session was already locked, so it was left as it was. |
| `notice_ui_unavailable` | failed | The session host could not be started or disconnected before it answered. |
| `policy_denied_on_device` | failed | The agent's local policy refused the command. |
| `invalid_payload` | failed | The signed payload did not have the shape this agent version expects. Nothing was done. |
| `unlock_key_missing` | failed | Vendor Lock or deadline: the device has no offline unlock key yet (enrolled before M3); it fetches one at the next certificate renewal. |
| `lost_mode_not_active` | failed | `locate_now`: Lost mode is not on, on this device. |
| `location_unavailable` | failed | `locate_now`: no position could be read. `detail` says why: `windows_location_off`, `no_fix` or `banner_not_shown`. |
| `internal_error` | failed | Unexpected error on the device. `detail` names the exception type only. |

## From the backend
| Code | Final state | Meaning |
|---|---|---|
| `agent_rejected` | failed | The agent refused the envelope with a signed security event. `result_detail` = the event type (`replay_rejected`, `signature_mismatch`, …). See ADR-0010. |
| `not_delivered_before_expiry` | expired | The device did not receive the command before `expires_at` (offline, or never polled). |
| `no_result_before_expiry` | expired | The device acknowledged receipt but no signed result arrived before expiry. |
| `cancelled` | cancelled | Withdrawn by the requester or an approver. `result_detail` = their reason. |
| `approver_rejected` | rejected | A Security Approver rejected the command. `result_detail` = their comment. |
| `device_not_found` / `device_not_enrolled` / `device_not_active` | rejected | Policy check: device state. |
| `device_not_on_rental` / `contract_not_active` | rejected | Policy check: lock applies only to a dispatched device on an active contract. |
| `plan_does_not_include_recover` / `location_not_enabled` / `not_disclosed` | rejected | Policy check: Lost mode needs the Recover plan, the organisation's location setting, and a contract that discloses management. |
| `lost_mode_already_open` / `lost_mode_not_active` | rejected | Policy check: one Lost mode at a time; `locate_now` and `lost_mode_off` need one. |
| `lock_not_allowed` | rejected | Policy check: the customer or contract consent flag does not allow lock (default deny, D4). |
| `lock_disabled_by_policy` | rejected | Policy check: a published policy disables lock for this device or customer. |
| `business_critical_ack_required` | rejected | Policy check: business-critical device without the requester's acknowledgement. |
| `not_in_warehouse` | rejected | Policy check: the QC test notice is only for devices in stock, provisioning or QC passed. |
| `notices_not_allowed` | rejected | Policy check: the customer or contract consent flag does not allow notices (default deny, D4). |
| `template_changed` | rejected | Policy check at approval: the template was retired or replaced after the request; request again with the current version. |
| `notice_ui_unavailable` / `user_not_logged_on` | failed | `show_notice`: nobody signed in at the console, or the session host could not start. |
