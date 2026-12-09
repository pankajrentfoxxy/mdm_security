// Run: npm test (node --test with type stripping; no browser needed).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { approvalView } from './approval.ts';

const approver = new Set(['command_read', 'command_approve']);
const cmd = { state: 'awaiting_approval', requested_by: 'u-requester' };

test('the requester never gets Approve, even as a Security Approver', () => {
  assert.equal(approvalView(cmd, 'u-requester', approver), 'own_request');
});
test('a different approver gets Approve', () => {
  assert.equal(approvalView(cmd, 'u-other', approver), 'decide');
});
test('no approve permission or not awaiting approval: no controls', () => {
  assert.equal(approvalView(cmd, 'u-other', new Set(['command_read'])), 'none');
  assert.equal(approvalView({ ...cmd, state: 'queued' }, 'u-other', approver), 'none');
});
