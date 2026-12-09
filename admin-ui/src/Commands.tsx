import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Anchor, Badge, Button, Checkbox, Code, Group, Modal, Paper, Select, SimpleGrid, Stack, Table, Text, Textarea, Timeline, Title,
} from '@mantine/core';
import { api, ApiError, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { stepUp } from './auth';
import { formatIst } from './time';
import { approvalView } from './approval';

type Command = Schemas['CommandDto'];

const ROUTINE = ['refresh_inventory', 'refresh_policy', 'collect_health', 'rotate_certificate'];
export const label = (s: string) => s.replaceAll('_', ' ');

/** Success only after the agent's signed result; every other state says what it is waiting for. */
const STATE: Record<string, { color: string; text: string }> = {
  requested: { color: 'gray', text: 'Requested' },
  policy_checked: { color: 'gray', text: 'Policy checked' },
  awaiting_approval: { color: 'yellow', text: 'Awaiting approval' },
  approved: { color: 'blue', text: 'Approved' },
  queued: { color: 'blue', text: 'Queued for delivery' },
  delivered: { color: 'cyan', text: 'Delivered — waiting for the signed result' },
  executed: { color: 'green', text: 'Executed (signed result received)' },
  failed: { color: 'red', text: 'Failed' },
  expired: { color: 'gray', text: 'Expired' },
  rejected: { color: 'orange', text: 'Rejected' },
  cancelled: { color: 'gray', text: 'Cancelled' },
};

export function StateBadge({ state }: { state: string }) {
  const s = STATE[state] ?? { color: 'gray', text: state };
  return <Badge color={s.color} variant={state === 'executed' ? 'filled' : 'light'}>{s.text}</Badge>;
}

export function StepUpHint({ error }: { error: unknown }) {
  if (!(error instanceof ApiError) || error.code !== 'step_up_required') return <ErrorBox error={error} />;
  return (
    <Alert color="yellow" title="Re-authentication needed">
      This action needs a fresh sign-in with multi-factor authentication.
      <Button size="xs" ml="sm" onClick={() => void stepUp()}>Re-authenticate</Button>
    </Alert>
  );
}

/** Safety UX for requesting a command from the device page (spec "Lock request safety UX"). */
export function RequestCommand({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const [open, setOpen] = useState(false);
  const [type, setType] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const [ack, setAck] = useState(false);
  const [criticalAck, setCriticalAck] = useState(false);
  const qc = useQueryClient();
  const [templateId, setTemplateId] = useState<string | null>(null);
  const types = [...(perms.has('command_request_sensitive') ? ['session_lock', 'show_notice'] : []), ...(perms.has('command_request_routine') ? ROUTINE : [])];
  const isLock = type === 'session_lock';
  const isNotice = type === 'show_notice';
  const templates = useQuery({
    queryKey: ['notice-templates'], enabled: open && isNotice,
    queryFn: async () => (await api.GET('/v1/notice-templates')).data!.filter((t) => t.status === 'published'),
  });
  const chosen = templates.data?.find((t) => t.id === templateId);
  const submit = useMutation({
    mutationFn: async () =>
      (await api.POST('/v1/devices/{id}/commands', {
        params: { path: { id: device.id } },
        body: { type: type!, reason, payload: (isNotice ? { template_id: templateId } : null) as never, expires_in_seconds: null, business_critical_acknowledged: criticalAck },
      })).data!,
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['commands'] }),
  });
  if (types.length === 0) return null;
  const close = () => { setOpen(false); setType(null); setTemplateId(null); setReason(''); setAck(false); setCriticalAck(false); submit.reset(); };
  const canSubmit = !!type && reason.trim().length >= 10 && (!isLock || ack) && (!isLock || !device.business_critical || criticalAck)
    && (!isNotice || !!templateId);
  const a = device.assignment;

  return (
    <>
      <Button variant="light" onClick={() => setOpen(true)}>Request command…</Button>
      <Modal opened={open} onClose={close} title={`Request a command for ${device.rentfoxxy_asset_id}`} size="lg">
        {submit.data ? (
          <Stack>
            <Group><StateBadge state={submit.data.state} /><Text size="sm">Correlation ID <Code>{submit.data.correlation_id}</Code></Text></Group>
            {submit.data.state === 'awaiting_approval' && <Text size="sm">An independent Security Approver must approve it before anything is sent.</Text>}
            {device.presence !== 'online' && (
              <Alert color="blue">
                The device is {label(device.presence)}. The command is queued until the device reconnects or the command expires at {formatIst(submit.data.expires_at)}.
              </Alert>
            )}
            <Button onClick={close}>Close</Button>
          </Stack>
        ) : (
          <Stack>
            <Paper withBorder p="sm">
              <SimpleGrid cols={2} spacing="xs">
                <Text size="sm">Device <b>{device.rentfoxxy_asset_id}</b> · {device.manufacturer} {device.model}</Text>
                <Text size="sm">Presence <b>{label(device.presence)}</b>, last heartbeat {formatIst(device.last_seen_at)}</Text>
                <Text size="sm">Customer <b>{a?.customer_name ?? 'not on rental'}</b>{a && ` · contract ${a.erp_contract_id} (${a.contract_status})`}</Text>
                <Text size="sm">Lock allowed by customer: <b>{a ? (a.lock_allowed ? 'yes' : 'no') : '—'}</b></Text>
              </SimpleGrid>
              {device.business_critical && <Badge color="orange" mt="xs">Business-critical device</Badge>}
            </Paper>
            <Select label="Command" data={types.map((t) => ({ value: t, label: label(t) }))} value={type} onChange={setType} required />
            {isLock && (
              <Alert color="yellow" title="What happens">
                The signed-in user sees a 60-second warning (“Your administrator has requested this device be locked. Save your work.”), then
                Windows locks normally. They unlock with their own sign-in as usual. Nothing is wiped, disabled or collected. Lock needs approval by
                a Security Approver other than you, and works only while the device is online before the command expires (24 h).
              </Alert>
            )}
            {isNotice && (
              <>
                <Select label="Approved notice template" data={templates.data?.map((t) => ({ value: t.id, label: `${t.name} v${t.version} (${t.category})` })) ?? []}
                  value={templateId} onChange={setTemplateId} required nothingFoundMessage="No published templates" />
                {chosen && (
                  <Alert color="blue" title="The user will see exactly this (placeholders filled by the server)">
                    <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>{chosen.body}</Text>
                    <Text size="xs" mt="xs">In a RentFoxxy-branded window with the support contact. They can close it; shown and closed times are reported.
                      {chosen.category === 'payment' && ' Payment notices need approval by a Security Approver other than you.'}
                      {' '}Needs customer consent for notices and an active contract.</Text>
                  </Alert>
                )}
                <Text size="sm">Notices allowed by customer: <b>{a ? (a.notices_allowed ? 'yes' : 'no') : '—'}</b></Text>
              </>
            )}
            <Textarea label="Reason (recorded in the audit log)" description="At least 10 characters." value={reason}
              onChange={(e) => setReason(e.currentTarget.value)} required autosize minRows={2} />
            {isLock && <Checkbox checked={ack} onChange={(e) => setAck(e.currentTarget.checked)}
              label="I have checked the device, customer and reason above, and I understand the user will be locked out until they sign in again." />}
            {isLock && device.business_critical && <Checkbox checked={criticalAck} onChange={(e) => setCriticalAck(e.currentTarget.checked)}
              label="This device is business-critical for the customer. I acknowledge the impact of locking it." />}
            {submit.error && <StepUpHint error={submit.error} />}
            <Group justify="flex-end">
              <Button variant="default" onClick={close}>Cancel</Button>
              <Button onClick={() => submit.mutate()} disabled={!canSubmit} loading={submit.isPending} color={isLock ? 'orange' : undefined}>
                {isLock ? 'Request lock' : 'Request'}
              </Button>
            </Group>
          </Stack>
        )}
      </Modal>
    </>
  );
}

export function CommandCenter({ onOpen }: { onOpen: (id: string) => void }) {
  const [state, setState] = useState<string | null>(null);
  const list = useQuery({
    queryKey: ['commands', state],
    queryFn: async () => (await api.GET('/v1/commands', { params: { query: { state: state ?? undefined, limit: 100 } } })).data!,
    refetchInterval: 10_000,
  });
  const fleet = useQuery({ queryKey: ['fleet'], queryFn: async () => (await api.GET('/v1/fleet/summary')).data!, refetchInterval: 30_000 });
  const secs = (v: number | null | undefined) => (v == null ? '—' : `${v.toFixed(1)} s`);
  return (
    <Stack>
      <Title order={3}>Command Center</Title>
      {fleet.data && (
        <Group>
          <Stat name="Commands, last 24 h" value={String(fleet.data.commands24h)} />
          <Stat name="Delivery latency p50" value={secs(fleet.data.receipt_p50_seconds)} />
          <Stat name="Delivery latency p95" value={secs(fleet.data.receipt_p95_seconds)} hint="Target under 60 s for online devices" />
          <Stat name="Failed, last 24 h" value={`${fleet.data.failed_commands24h}${fleet.data.failed_rate_percent != null ? ` (${fleet.data.failed_rate_percent}%)` : ''}`} />
        </Group>
      )}
      <Select label="State" clearable w={260} value={state} onChange={setState} data={Object.entries(STATE).map(([s, v]) => ({ value: s, label: v.text }))} />
      {list.error && <ErrorBox error={list.error} />}
      <Table striped highlightOnHover>
        <Table.Thead>
          <Table.Tr><Table.Th>Requested (IST)</Table.Th><Table.Th>Type</Table.Th><Table.Th>Device</Table.Th><Table.Th>State</Table.Th><Table.Th>Correlation ID</Table.Th></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {list.data?.items.map((c) => (
            <Table.Tr key={c.id} onClick={() => onOpen(c.id)} style={{ cursor: 'pointer' }}>
              <Table.Td>{formatIst(c.created_at)}</Table.Td>
              <Table.Td><Anchor component="button" onClick={() => onOpen(c.id)}>{label(c.type)}</Anchor></Table.Td>
              <Table.Td><Code>{c.device_id.slice(0, 8)}</Code></Table.Td>
              <Table.Td><StateBadge state={c.state} /></Table.Td>
              <Table.Td><Code>{c.correlation_id}</Code></Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {list.data?.items.length === 0 && <Text c="dimmed">No commands.</Text>}
    </Stack>
  );
}

export function Stat({ name, value, hint }: { name: string; value: string; hint?: string }) {
  return (
    <Paper withBorder p="md" miw={170}>
      <Text size="xs" c="dimmed">{name}</Text>
      <Text fz={26} fw={600}>{value}</Text>
      {hint && <Text size="xs" c="dimmed">{hint}</Text>}
    </Paper>
  );
}

export function CommandDetail({ id, me, perms, onBack }: { id: string; me: Schemas['MeDto']; perms: Set<string>; onBack: () => void }) {
  const qc = useQueryClient();
  const detail = useQuery({
    queryKey: ['command', id],
    queryFn: async () => (await api.GET('/v1/commands/{id}', { params: { path: { id } } })).data!,
    refetchInterval: (q) => (['executed', 'failed', 'expired', 'rejected', 'cancelled'].includes(q.state.data?.command.state ?? '') ? false : 5_000),
  });
  const [comment, setComment] = useState('');
  const refresh = () => void qc.invalidateQueries({ queryKey: ['command', id] });
  const decide = useMutation({
    mutationFn: async (decision: 'approved' | 'rejected') =>
      (await api.POST('/v1/commands/{id}/approvals', { params: { path: { id } }, body: { decision, comment: comment || null } })).data!,
    onSuccess: refresh,
  });
  const cancel = useMutation({
    mutationFn: async () => (await api.POST('/v1/commands/{id}/cancel', { params: { path: { id } }, body: { reason: comment } })).data!,
    onSuccess: refresh,
  });
  if (detail.error) return <ErrorBox error={detail.error} />;
  const d = detail.data;
  if (!d) return null;
  const c: Command = d.command;
  const mine = c.requested_by === me.id;
  const view = approvalView(c, me.id, perms);
  const cancellable = ['awaiting_approval', 'approved', 'queued'].includes(c.state) && (mine || perms.has('command_approve'));

  return (
    <Stack>
      <Anchor component="button" onClick={onBack} size="sm">← Command Center</Anchor>
      <Group justify="space-between">
        <Title order={3}>{label(c.type)} · {d.device_asset_id}</Title>
        <StateBadge state={c.state} />
      </Group>
      <Text size="sm">Correlation ID <Code>{c.correlation_id}</Code> · command <Code>{c.id}</Code></Text>
      {c.state === 'queued' && d.device_presence !== 'online' && (
        <Alert color="blue">The device is {label(d.device_presence)} (last heartbeat {formatIst(d.device_last_seen_at)}). The command is queued until the device reconnects or the command expires at {formatIst(c.expires_at)}.</Alert>
      )}
      {['failed', 'rejected', 'expired', 'cancelled'].includes(c.state) && c.result_code && (
        <Alert color={c.state === 'failed' ? 'red' : 'gray'} title={label(c.result_code)}>{c.result_detail}</Alert>
      )}
      <Paper withBorder p="md">
        <SimpleGrid cols={{ base: 1, md: 2 }}>
          <Text size="sm">Reason: {c.reason}</Text>
          <Text size="sm">Sensitivity: {c.sensitivity}{c.approvals_required > 0 && ` · needs ${c.approvals_required} independent approval`}</Text>
          <Text size="sm">Expires {formatIst(c.expires_at)}</Text>
          <Text size="sm">Signed with key <Code>{c.key_id ?? '— (not yet signed)'}</Code>, policy version {c.policy_version ?? '—'}</Text>
          <Text size="sm">Receipt (delivered) {formatIst(c.delivered_at)}</Text>
          <Text size="sm">Result (executed) {formatIst(c.executed_at)}</Text>
        </SimpleGrid>
      </Paper>

      {view !== 'none' && (
        <Paper withBorder p="md">
          <Title order={5} mb="xs">Approval</Title>
          {view === 'own_request' ? (
            <Alert color="gray">You requested this command. Another Security Approver must decide; you cannot approve your own request.</Alert>
          ) : (
            <Stack>
              <Text size="sm">Check the device, customer and reason. Approving signs the command and sends it to the device. A fresh MFA sign-in is required.</Text>
              {c.type === 'vendor_lock' && (
                <Alert color="red" title="Vendor Lock">
                  Approving locks this laptop until an unlock code is entered or an online unlock is sent. Check the contract, the notice already shown and
                  the evidence. The server re-checks the Protect plan, disclosure and 72-hour notice period before sending.
                </Alert>
              )}
              <Textarea label="Comment (required to reject)" value={comment} onChange={(e) => setComment(e.currentTarget.value)} autosize />
              {decide.error && <StepUpHint error={decide.error} />}
              <Group>
                <Button color="orange" onClick={() => decide.mutate('approved')} loading={decide.isPending}>Approve</Button>
                <Button variant="default" onClick={() => decide.mutate('rejected')} disabled={comment.trim().length < 10}>Reject</Button>
              </Group>
            </Stack>
          )}
        </Paper>
      )}
      {cancellable && (
        <Paper withBorder p="md">
          <Title order={5} mb="xs">Withdraw</Title>
          <Group align="flex-end">
            <Textarea label="Reason" value={comment} onChange={(e) => setComment(e.currentTarget.value)} autosize w={420} />
            <Button variant="default" onClick={() => cancel.mutate()} disabled={comment.trim().length < 10} loading={cancel.isPending}>Cancel command</Button>
          </Group>
          {cancel.error && <ErrorBox error={cancel.error} />}
        </Paper>
      )}

      {d.notice && (
        <Paper withBorder p="md">
          <Title order={5} mb="xs">Notice ({d.notice.category.replace('_', ' ')}{d.notice.template_id ? `, template v${d.notice.template_version}` : ''})</Title>
          <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>{d.notice.rendered_text}</Text>
          <Text size="sm" mt="xs">Support contact shown: {d.notice.support_contact}</Text>
          <Text size="sm" c="dimmed" mt="xs">Shown {formatIst(d.notice.shown_at)} · dismissed by the user {formatIst(d.notice.dismissed_at)}</Text>
        </Paper>
      )}

      <Paper withBorder p="md">
        <Title order={5} mb="sm">History</Title>
        <Timeline bulletSize={14} lineWidth={2} active={d.transitions.length}>
          {d.transitions.map((t, i) => (
            <Timeline.Item key={i} title={STATE[t.to]?.text ?? t.to}>
              <Text size="xs" c="dimmed">{formatIst(t.at)} · {t.actor_type}:{t.actor_id} · correlation <Code>{c.correlation_id.slice(0, 8)}</Code></Text>
              {t.reason && <Text size="sm">{t.reason}</Text>}
            </Timeline.Item>
          ))}
        </Timeline>
        {d.approvals.length > 0 && (
          <Table mt="md">
            <Table.Thead><Table.Tr><Table.Th>Approver</Table.Th><Table.Th>Decision</Table.Th><Table.Th>MFA at</Table.Th><Table.Th>Comment</Table.Th></Table.Tr></Table.Thead>
            <Table.Tbody>
              {d.approvals.map((a) => (
                <Table.Tr key={a.approver_id}>
                  <Table.Td><Code>{a.approver_id.slice(0, 8)}</Code></Table.Td>
                  <Table.Td>{a.decision}</Table.Td>
                  <Table.Td>{formatIst(a.step_up_auth_at)}</Table.Td>
                  <Table.Td>{a.comment}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )}
      </Paper>
    </Stack>
  );
}
