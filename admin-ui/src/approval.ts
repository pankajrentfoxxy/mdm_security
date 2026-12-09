/**
 * Who sees the approve/reject controls. The requester never does, even holding Security Approver (separation of duties);
 * the API refuses anyway (403 self_approval): the UI only hides what the API forbids.
 */
export function approvalView(c: { state: string; requested_by: string }, meId: string, perms: Set<string>): 'none' | 'own_request' | 'decide' {
  if (!perms.has('command_approve') || c.state !== 'awaiting_approval') return 'none';
  return c.requested_by === meId ? 'own_request' : 'decide';
}
