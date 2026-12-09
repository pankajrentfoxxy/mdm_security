# ADR-0011: Session host over a local named pipe; lock = LockWorkStation

Status: accepted (Phase 2)

## Context
The service runs as LocalSystem in session 0, so it cannot show UI or lock a user session. The agent must open no listening ports, and
the lock must be the normal Windows lock (the user unlocks with their own sign-in). Nothing may weaken Windows security.

## Decision
- `RdcSessionHost.exe` (WinForms) runs in the interactive session. The service starts it **on demand** in the console session
  (`WTSQueryUserToken` + `CreateProcessAsUser`, desktop `winsta0\default`) when a lock arrives and no host is connected.
- The IPC is the named pipe `\\.\pipe\rdc-session-host`, created by the service. Its ACL: deny NETWORK; allow SYSTEM and the service account
  full control; allow INTERACTIVE read/write. A named pipe is not a TCP/UDP port, and remote use is denied by the ACL. The client's
  Windows session comes from the OS (`GetNamedPipeClientSessionId`), never from the message.
- Lock flow: the host shows "Your administrator has requested this device be locked. Save your work." with a 60-second countdown and a
  "Lock now" button, and has no way to dismiss it. Then it calls `LockWorkStation()`.
  - Result codes: `ok`, `session_already_locked`, or `internal_error` if `LockWorkStation` fails.
  - Set by the service: `user_not_logged_on` (no user on the console session) and `notice_ui_unavailable` (the host could not start or disconnected).
- Dev user-scope mode starts the host with `Process.Start`, because the service already runs as the console user.

## Alternatives
- HKLM Run key at logon: simpler, but a killed host stays gone until next logon. On-demand launch recovers.
- `WTSDisconnectSession` / custom lock screens: not the normal lock. Rejected.

## Consequences
- The user can lock earlier ("Lock now") but cannot postpone. The lock itself is undone only by the user's normal sign-in.
- Fast user switching: only the console session is locked. RDP sessions are out of scope for the MVP.
