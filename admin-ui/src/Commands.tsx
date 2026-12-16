import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Anchor, Badge, Button, Checkbox, Code, Group, Modal, Paper, PasswordInput, Select, SimpleGrid, Stack, Table, Text, TextInput, Textarea, Timeline, Title,
} from '@mantine/core';
import { api, ApiError, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { isBuiltInSession, setBuiltInSession, stepUp } from './auth';
import { formatIst } from './time';
import { approvalView } from './approval';
import { IconAlertTriangle, IconClockHour4, IconGauge, IconTerminal2 } from '@tabler/icons-react';
import { EmptyState, PageHeader, StatCard } from './ui';
import { WipeStatus, WipeSummary } from './Wipe';

type Command = Schemas['CommandDto'];

const ROUTINE = ['refresh_inventory', 'refresh_policy', 'collect_health', 'rotate_certificate'];
export const label = (s: string) => s.replaceAll('_', ' ');

/** Command types in plain words. */
export const COMMAND_LABEL: Record<string, string> = {
  refresh_inventory: 'Refresh hardware details', refresh_policy: 'Refresh settings', collect_health: 'Collect health report',
  rotate_certificate: 'Renew device certificate', session_lock: 'Lock the screen', show_notice: 'Show a message on screen',
  vendor_lock: 'Vendor Lock', vendor_unlock: 'Unlock (online)', set_checkin_deadline: 'Set offline deadline',
  lost_mode_on: 'Turn on Lost mode', lost_mode_off: 'Turn off Lost mode', locate_now: 'Locate now',
  wipe_return_sanitisation: 'Wipe (returned laptop)', wipe_stolen: 'Wipe (stolen laptop)', wipe_customer_requested: 'Wipe (customer asked)',
};
export const commandLabel = (t: string) => COMMAND_LABEL[t] ?? label(t);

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

export function StateBadge({ state, type }: { state: string; type?: string }) {
  // Windows only says it accepted the order. Never shown as done here: a person verifies it on the device page.
  if (state === 'executed' && type?.startsWith('wipe_')) return <Badge color="orange" variant="light">Wipe started — not proof</Badge>;
  const s = STATE[state] ?? { color: 'gray', text: state };
  return <Badge color={s.color} variant={state === 'executed' ? 'filled' : 'light'}>{s.text}</Badge>;
}

export function StepUpHint({ error }: { error: unknown }) {
  if (!(error instanceof ApiError) || error.code !== 'step_up_required') return <ErrorBox error={error} />;
  return isBuiltInSession() ? <BuiltInStepUp /> : (
    <Alert color="yellow" title="Re-authentication needed">
      This action needs a fresh sign-in with multi-factor authentication.
      <Button size="xs" ml="sm" onClick={() => void stepUp()}>Re-authenticate</Button>
    </Alert>
  );
}

/** Built-in accounts confirm in place (signing in again is the step-up), so the open form and its inputs are kept. */
function BuiltInStepUp() {
  const me = useQueryClient().getQueryData<Schemas['MeDto']>(['me']);
  const [password, setPassword] = useState('');
  const [code, setCode] = useState('');
  const confirm = useMutation({
    mutationFn: async () => (await api.POST('/v1/auth/login', {
      body: { organisation: me?.tenant?.slug ?? '', email: me?.email ?? '', password, code: code.trim() },
    })).data!,
    onSuccess: (r) => setBuiltInSession(r.access_token, r.expires_at),
  });
  if (confirm.isSuccess) return <Alert color="green" title="Confirmed">Now press the button again to finish (within 5 minutes).</Alert>;
  return (
    <Alert color="yellow" title="Confirm it's you">
      <Text size="sm" mb="xs">This action needs your password and a fresh code from your authenticator app.</Text>
      <Group align="flex-end" gap="xs">
        <PasswordInput size="xs" w={170} label="Password" value={password} onChange={(e) => setPassword(e.currentTarget.value)} autoComplete="current-password" />
        <TextInput size="xs" label="6-digit code" w={110} inputMode="numeric" maxLength={6} value={code} onChange={(e) => setCode(e.currentTarget.value)} autoComplete="one-time-code" />
        <Button size="xs" loading={confirm.isPending} disabled={!password || code.trim().length !== 6} onClick={() => confirm.mutate()}>Confirm</Button>
      </Group>
      {confirm.error && <ErrorBox error={confirm.error} />}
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
            <Paper p="md">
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
                    <Text size="xs" mt="xs">In a window showing your organisation's name and support contact. They can close it; shown and closed times are reported.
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
    <>
      <PageHeader title="Commands and approvals" description="Everything sent to devices: who asked, who approved, and whether the device confirmed it. Risky commands wait for a second person." />
      <Stack>
        {fleet.data && (
          <SimpleGrid cols={{ base: 1, xs: 2, lg: 4 }}>
            <StatCard label="Commands, last 24 h" value={String(fleet.data.commands24h)} icon={IconTerminal2} />
            <StatCard label="Typical delivery time" value={secs(fleet.data.receipt_p50_seconds)} hint="For devices that are online" icon={IconClockHour4} />
            <StatCard label="Slowest 5% delivered within" value={secs(fleet.data.receipt_p95_seconds)} hint="Target: under 60 seconds" icon={IconGauge} />
            <StatCard label="Failed, last 24 h" value={`${fleet.data.failed_commands24h}`} hint={fleet.data.failed_rate_percent != null ? `${fleet.data.failed_rate_percent}% of all` : undefined}
              icon={IconAlertTriangle} color={fleet.data.failed_commands24h ? 'red' : 'green'} />
          </SimpleGrid>
        )}
        <Select label="Show" clearable placeholder="All states" w={300} value={state} onChange={setState} data={Object.entries(STATE).map(([s, v]) => ({ value: s, label: v.text }))} />
        {list.error && <ErrorBox error={list.error} />}
        <Paper p={0} style={{ overflow: 'hidden' }}>
          {list.data?.items.length === 0 ? (
            <EmptyState icon={IconTerminal2} title="No commands here">Commands are requested from a device's page.</EmptyState>
          ) : (
            <Table.ScrollContainer minWidth={760}>
              <Table highlightOnHover>
                <Table.Thead>
                  <Table.Tr><Table.Th>Command</Table.Th><Table.Th>Device</Table.Th><Table.Th>State</Table.Th><Table.Th>Requested (IST)</Table.Th></Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {list.data?.items.map((c) => (
                    <Table.Tr key={c.id} onClick={() => onOpen(c.id)} className="ds-row-link" tabIndex={0} onKeyDown={(e) => { if (e.key === 'Enter') onOpen(c.id); }}>
                      <Table.Td><Text size="sm" fw={600}>{commandLabel(c.type)}</Text><Text size="xs" c="dimmed" lineClamp={1}>{c.reason}</Text></Table.Td>
                      <Table.Td><Text size="sm">{c.device_asset_id ?? c.device_id.slice(0, 8)}</Text></Table.Td>
                      <Table.Td><StateBadge state={c.state} type={c.type} /></Table.Td>
                      <Table.Td style={{ whiteSpace: 'nowrap' }}><Text size="sm">{formatIst(c.created_at)}</Text></Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          )}
        </Paper>
      </Stack>
    </>
  );
}

export function Stat({ name, value, hint }: { name: string; value: string; hint?: string }) {
  return (
    <Paper p="lg" miw={170}>
      <Text size="sm" c="dimmed" fw={600}>{name}</Text>
      <Text fz={28} fw={700} mt={4}>{value}</Text>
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
  const [assetId, setAssetId] = useState('');
  const refresh = () => void qc.invalidateQueries({ queryKey: ['command', id] });
  const decide = useMutation({
    mutationFn: async (decision: 'approved' | 'rejected') =>
      (await api.POST('/v1/commands/{id}/approvals', { params: { path: { id } }, body: { decision, comment: comment || null, confirm_asset_id: assetId.trim() || null } })).data!,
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
        <Title order={2} fz={26}>{commandLabel(c.type)} · {d.device_asset_id}</Title>
        <StateBadge state={c.state} type={c.type} />
      </Group>
      <Text size="sm">Correlation ID <Code>{c.correlation_id}</Code> · command <Code>{c.id}</Code></Text>
      {c.state === 'queued' && d.device_presence !== 'online' && (
        <Alert color="blue">The device is {label(d.device_presence)} (last heartbeat {formatIst(d.device_last_seen_at)}). The command is queued until the device reconnects or the command expires at {formatIst(c.expires_at)}.</Alert>
      )}
      {['failed', 'rejected', 'expired', 'cancelled'].includes(c.state) && c.result_code && (
        <Alert color={c.state === 'failed' ? 'red' : 'gray'} title={label(c.result_code)}>{c.result_detail}</Alert>
      )}
      <Paper p="lg">
        <SimpleGrid cols={{ base: 1, md: 2 }}>
          <Text size="sm">Reason: {c.reason}</Text>
          <Text size="sm">Sensitivity: {c.sensitivity}{c.approvals_required > 0 && ` · needs ${c.approvals_required} independent approval${c.approvals_required > 1 ? 's' : ''}`}</Text>
          <Text size="sm">Expires {formatIst(c.expires_at)}</Text>
          <Text size="sm">Signed with key <Code>{c.key_id ?? '— (not yet signed)'}</Code>, policy version {c.policy_version ?? '—'}</Text>
          <Text size="sm">Receipt (delivered) {formatIst(c.delivered_at)}</Text>
          <Text size="sm">Result (executed) {formatIst(c.executed_at)}</Text>
        </SimpleGrid>
      </Paper>

      {d.wipe && (
        <Paper p="lg">
          <Group justify="space-between" mb="xs"><Title order={5}>Wipe</Title><WipeStatus wipe={d.wipe} /></Group>
          <WipeSummary wipe={d.wipe} />
        </Paper>
      )}

      {view !== 'none' && (
        <Paper p="lg">
          <Title order={5} mb="xs">Approval</Title>
          {view === 'own_request' ? (
            <Alert color="gray">You requested this command. Another Security Approver must decide; you cannot approve your own request.</Alert>
          ) : d.approvals.some((a) => a.approver_id === me.id) ? (
            <Alert color="gray">You approved this. It waits for a second Security Approver.</Alert>
          ) : (
            <Stack>
              <Text size="sm">Check the device, customer and reason. Approving signs the command and sends it to the device. A fresh MFA sign-in is required.</Text>
              {c.type === 'vendor_lock' && (
                <Alert color="red" title="Vendor Lock">
                  Approving locks this laptop until an unlock code is entered or an online unlock is sent. Check the contract, the notice already shown and
                  the evidence. The server re-checks the Protect plan, disclosure and 72-hour notice period before sending.
                </Alert>
              )}
              {d.wipe && (
                <>
                  <Alert color="red" title="This destroys all data on the laptop">
                    It cannot be undone, and it cannot be stopped once the laptop has received it. {d.approvals.length === 0 ? 'After you, a second Security Approver must also agree.'
                      : 'Another Security Approver has agreed: your approval sends it.'}
                  </Alert>
                  <TextInput label={`Type the asset ID, ${d.device_asset_id}, to approve`} value={assetId} onChange={(e) => setAssetId(e.currentTarget.value)} autoComplete="off" />
                </>
              )}
              <Textarea label="Comment (required to reject)" value={comment} onChange={(e) => setComment(e.currentTarget.value)} autosize />
              {decide.error && <StepUpHint error={decide.error} />}
              <Group>
                <Button color="orange" onClick={() => decide.mutate('approved')} disabled={!!d.wipe && assetId.trim() !== d.device_asset_id} loading={decide.isPending}>Approve</Button>
                <Button variant="default" onClick={() => decide.mutate('rejected')} disabled={comment.trim().length < 10}>Reject</Button>
              </Group>
            </Stack>
          )}
        </Paper>
      )}
      {cancellable && (
        <Paper p="lg">
          <Title order={5} mb="xs">Withdraw</Title>
          <Group align="flex-end">
            <Textarea label="Reason" value={comment} onChange={(e) => setComment(e.currentTarget.value)} autosize w={420} />
            <Button variant="default" onClick={() => cancel.mutate()} disabled={comment.trim().length < 10} loading={cancel.isPending}>Cancel command</Button>
          </Group>
          {cancel.error && <ErrorBox error={cancel.error} />}
        </Paper>
      )}

      {d.notice && (
        <Paper p="lg">
          <Title order={5} mb="xs">Notice ({d.notice.category.replace('_', ' ')}{d.notice.template_id ? `, template v${d.notice.template_version}` : ''})</Title>
          <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>{d.notice.rendered_text}</Text>
          <Text size="sm" mt="xs">Support contact shown: {d.notice.support_contact}</Text>
          <Text size="sm" c="dimmed" mt="xs">Shown {formatIst(d.notice.shown_at)} · dismissed by the user {formatIst(d.notice.dismissed_at)}</Text>
        </Paper>
      )}

      <Paper p="lg">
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
