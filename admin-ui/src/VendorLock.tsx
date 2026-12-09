import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Badge, Button, Checkbox, Code, Group, Modal, NumberInput, Paper, SegmentedControl, Select, Stack, Table, Text, TextInput, Textarea, Title,
} from '@mantine/core';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { PageHeader } from './ui';
import { StepUpHint } from './Commands';
import { formatIst } from './time';

const label = (s: string) => s.replace(/_/g, ' ');
const CATEGORIES = ['non_payment', 'non_return', 'lost', 'stolen', 'contract_breach', 'other'];
const STATE_COLOR: Record<string, string> = { pending: 'blue', active: 'red', unlocked: 'green', not_applied: 'gray' };

/** Shown once: the code is never stored and cannot be fetched again. */
function OneTimeCode({ code, onClose }: { code: string; onClose: () => void }) {
  return (
    <Stack>
      <Alert color="yellow" title="Shown once">Read this code to the customer now. Devisafe Everywhere does not store it and cannot show it again.</Alert>
      <Code block fz="xl" ta="center">{code}</Code>
      <Button onClick={onClose}>Done</Button>
    </Stack>
  );
}

/** Vendor Lock request (ADR-0022): sensitive, needs an independent Security Approver, the Protect plan and the notice period. */
export function RequestVendorLock({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const qc = useQueryClient();
  const [open, setOpen] = useState(false);
  const [category, setCategory] = useState<string | null>(null);
  const [evidence, setEvidence] = useState('');
  const [reason, setReason] = useState('');
  const [ack, setAck] = useState(false);
  const [criticalAck, setCriticalAck] = useState(false);
  const submit = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/commands', {
      params: { path: { id: device.id } },
      body: {
        type: 'vendor_lock', reason, expires_in_seconds: null, business_critical_acknowledged: criticalAck,
        payload: { reason_category: category, ...(evidence.trim() ? { evidence_ref: evidence.trim() } : {}) } as never,
      },
    })).data!,
    onSuccess: () => { void qc.invalidateQueries({ queryKey: ['commands'] }); void qc.invalidateQueries({ queryKey: ['locks', device.id] }); },
  });
  if (!perms.has('vendor_lock_request')) return null;
  const close = () => { setOpen(false); setCategory(null); setEvidence(''); setReason(''); setAck(false); setCriticalAck(false); submit.reset(); };
  const ok = !!category && reason.trim().length >= 20 && ack && (!device.business_critical || criticalAck);
  return (
    <>
      <Button variant="light" color="red" onClick={() => setOpen(true)}>Request Vendor Lock…</Button>
      <Modal opened={open} onClose={close} title={`Vendor Lock for ${device.rentfoxxy_asset_id}`} size="lg">
        {submit.data ? (
          <Stack>
            <Text size="sm">Requested. Correlation ID <Code>{submit.data.correlation_id}</Code>. An independent Security Approver must approve it before anything is sent.</Text>
            <Button onClick={close}>Close</Button>
          </Stack>
        ) : (
          <Stack>
            <Alert color="red" title="What happens">
              After approval the signed-in user gets a 5-minute warning to save their work, then the laptop locks and stays locked until an
              unlock code is entered or you send an online unlock. The lock screen shows your company, the device reference, the reason category
              and your support contact. Nothing is wiped and no files are read. Windows sign-in, BitLocker, Defender and Secure Boot are untouched.
            </Alert>
            <Alert color="gray">
              Needs the Protect plan and Vendor Lock disclosed in the customer's contract. For non-payment, non-return, contract breach and other, a
              payment or administrative notice must have been shown at least 72 hours earlier. Lost and stolen devices are exempt.
            </Alert>
            <Select label="Reason category (shown on the lock screen)" data={CATEGORIES.map((c) => ({ value: c, label: label(c) }))} value={category} onChange={setCategory} required />
            <TextInput label="Evidence reference (optional, never sent to the device)" description="Invoice, ticket or police report number." value={evidence}
              onChange={(e) => setEvidence(e.currentTarget.value)} maxLength={200} />
            <Textarea label="Reason (recorded in the audit log)" description="At least 20 characters." value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize minRows={2} />
            <Checkbox checked={ack} onChange={(e) => setAck(e.currentTarget.checked)}
              label="I have checked the device, customer, contract and reason, and I understand the user cannot use this laptop until it is unlocked." />
            {device.business_critical && <Checkbox checked={criticalAck} onChange={(e) => setCriticalAck(e.currentTarget.checked)}
              label="This device is business-critical for the customer. I acknowledge the impact of locking it." />}
            {submit.error && <StepUpHint error={submit.error} />}
            <Group justify="flex-end">
              <Button variant="default" onClick={close}>Cancel</Button>
              <Button color="red" onClick={() => submit.mutate()} disabled={!ok} loading={submit.isPending}>Request lock</Button>
            </Group>
          </Stack>
        )}
      </Modal>
    </>
  );
}

/** Locks on one device, with offline unlock codes, recovery codes, online unlock and the check-in deadline. */
export function DeviceLocks({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const id = device.id;
  const qc = useQueryClient();
  const locks = useQuery({ queryKey: ['locks', id], queryFn: async () => (await api.GET('/v1/devices/{id}/locks', { params: { path: { id } } })).data! });
  const refresh = () => void qc.invalidateQueries({ queryKey: ['locks', id] });
  const [issuing, setIssuing] = useState<string | null>(null);
  const [kind, setKind] = useState('temporary');
  const [hours, setHours] = useState<number | string>(24);
  const [reason, setReason] = useState('');
  const [recovery, setRecovery] = useState(false);
  const [deadline, setDeadline] = useState<number | string>('');
  const reset = () => { setIssuing(null); setRecovery(false); setReason(''); issue.reset(); recover.reset(); };
  const issue = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/locks/{lockId}/unlock-codes', {
      params: { path: { id, lockId: issuing! } }, body: { kind, valid_hours: kind === 'temporary' ? Number(hours) : null, reason },
    })).data!,
    onSuccess: refresh,
  });
  const recover = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/recovery-codes', { params: { path: { id } }, body: { reason } })).data!,
  });
  const command = useMutation({
    mutationFn: async (body: { type: string; payload: unknown; reason: string }) => (await api.POST('/v1/devices/{id}/commands', {
      params: { path: { id } }, body: { ...body, payload: body.payload as never, expires_in_seconds: null, business_critical_acknowledged: false },
    })).data!,
    onSuccess: () => { refresh(); void qc.invalidateQueries({ queryKey: ['commands'] }); },
  });
  const canIssue = perms.has('unlock_code_issue');
  const open = locks.data?.filter((l) => l.state === 'pending' || l.state === 'active') ?? [];
  const result = issue.data?.code ?? recover.data?.code;

  return (
    <Paper p="lg">
      <Group justify="space-between" mb="xs">
        <Title order={5}>Vendor Lock</Title>
        <RequestVendorLock device={device} perms={perms} />
      </Group>
      {locks.error && <ErrorBox error={locks.error} />}
      {locks.data?.length === 0 && <Text size="sm" c="dimmed">No Vendor Lock has been requested for this device.</Text>}
      {(locks.data?.length ?? 0) > 0 && (
        <Table>
          <Table.Thead><Table.Tr><Table.Th>State</Table.Th><Table.Th>Category</Table.Th><Table.Th>Requested</Table.Th><Table.Th>Codes issued</Table.Th><Table.Th /></Table.Tr></Table.Thead>
          <Table.Tbody>
            {locks.data!.map((l) => (
              <Table.Tr key={l.id}>
                <Table.Td><Badge color={STATE_COLOR[l.state] ?? 'gray'} variant="light">{label(l.state)}</Badge></Table.Td>
                <Table.Td>{label(l.reason_category)}</Table.Td>
                <Table.Td><Text size="xs">{formatIst(l.created_at)}</Text>{l.evidence_ref && <Text size="xs" c="dimmed">Evidence {l.evidence_ref}</Text>}</Table.Td>
                <Table.Td><Text size="xs">{l.codes.map((c) => `${c.kind}${c.valid_hours ? ` ${c.valid_hours} h` : ''}${c.used_at ? ' (used)' : ''}`).join(', ') || '—'}</Text></Table.Td>
                <Table.Td>
                  {(l.state === 'pending' || l.state === 'active') && (
                    <Group gap="xs">
                      {canIssue && <Button size="xs" variant="default" onClick={() => setIssuing(l.id)}>Unlock code…</Button>}
                      {perms.has('command_request_routine') && <Button size="xs" variant="default" loading={command.isPending}
                        onClick={() => command.mutate({ type: 'vendor_unlock', payload: { lock_id: l.id }, reason: 'Online unlock from the admin console' })}>Unlock online</Button>}
                    </Group>
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
      {command.error && <StepUpHint error={command.error} />}
      {command.data && <Text size="sm" mt="xs">Sent as command <Code>{command.data.correlation_id}</Code>; it takes effect when the device is next online.</Text>}

      <Group mt="md" align="flex-end">
        {perms.has('command_request_routine') && (
          <>
            <NumberInput label="Offline check-in deadline (days)" description="7–60. Restricts the laptop if it has not reached the server for this long. Empty removes it."
              min={7} max={60} value={deadline} onChange={setDeadline} w={300} />
            <Button variant="default" loading={command.isPending}
              onClick={() => command.mutate({ type: 'set_checkin_deadline', payload: { checkin_deadline_days: deadline === '' ? null : Number(deadline) }, reason: 'Check-in deadline set from the admin console' })}>
              Set deadline
            </Button>
          </>
        )}
        {perms.has('recovery_code_issue') && <Button variant="default" color="orange" onClick={() => setRecovery(true)}>Recovery code…</Button>}
      </Group>
      {open.length === 0 && <Text size="xs" c="dimmed" mt="xs">A recovery code unlocks this device whatever the reason it is restricted (check-in deadline or a lock the server no longer knows about).</Text>}

      <Modal opened={!!issuing || recovery} onClose={reset} title={recovery ? 'Issue a recovery code' : 'Issue an unlock code'}>
        {result ? <OneTimeCode code={result} onClose={reset} /> : (
          <Stack>
            {!recovery && <SegmentedControl data={[{ value: 'temporary', label: 'Temporary' }, { value: 'permanent', label: 'Permanent (ends the lock)' }]} value={kind} onChange={setKind} />}
            {!recovery && kind === 'temporary' && <NumberInput label="Valid for (hours)" min={1} max={72} value={hours} onChange={setHours} />}
            {recovery && <Alert color="orange">A recovery code clears any restriction on this one device. It needs a Security Approver and a fresh MFA sign-in.</Alert>}
            <Textarea label="Reason (recorded in the audit log)" description="At least 10 characters." value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize />
            {(issue.error || recover.error) && <StepUpHint error={issue.error ?? recover.error} />}
            <Button onClick={() => (recovery ? recover.mutate() : issue.mutate())} disabled={reason.trim().length < 10} loading={issue.isPending || recover.isPending}>Issue code</Button>
          </Stack>
        )}
      </Modal>
    </Paper>
  );
}

/** Escrowed BitLocker recovery keys and BIOS supervisor passwords: metadata only until a Security Approver reveals one. */
export function DeviceEscrow({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const id = device.id;
  const qc = useQueryClient();
  const list = useQuery({ queryKey: ['escrow', id], queryFn: async () => (await api.GET('/v1/devices/{id}/escrow', { params: { path: { id } } })).data! });
  const [revealing, setRevealing] = useState<string | null>(null);
  const [bios, setBios] = useState(false);
  const [oem, setOem] = useState<string | null>((device.manufacturer ?? '').toLowerCase().match(/dell|hp|lenovo/)?.[0] ?? null);
  const [reason, setReason] = useState('');
  const reveal = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/escrow/{secretId}/reveal', { params: { path: { id, secretId: revealing! } }, body: { reason } })).data!,
  });
  const generate = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/escrow/bios-password', { params: { path: { id } }, body: { oem: oem!, reason } })).data!,
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['escrow', id] }),
  });
  const close = () => { setRevealing(null); setBios(false); setReason(''); reveal.reset(); generate.reset(); };
  const value = reveal.data?.value ?? generate.data?.value;
  const canRead = perms.has('secret_escrow_read');
  return (
    <Paper p="lg">
      <Group justify="space-between" mb="xs">
        <Title order={5}>Escrowed secrets</Title>
        {perms.has('secret_escrow_read') && <Button size="xs" variant="default" onClick={() => setBios(true)}>New BIOS password…</Button>}
      </Group>
      <Text size="xs" c="dimmed" mb="xs">Recovery keys the agent sends every day, and firmware (BIOS) passwords created here. Viewing one needs a reason and is recorded.</Text>
      {list.error && <ErrorBox error={list.error} />}
      {list.data?.length === 0 && <Text size="sm" c="dimmed">Nothing escrowed yet.</Text>}
      {(list.data?.length ?? 0) > 0 && (
        <Table>
          <Table.Tbody>
            {list.data!.map((s) => (
              <Table.Tr key={s.id}>
                <Table.Td>{s.kind === 'bitlocker_recovery' ? 'BitLocker recovery key' : 'BIOS supervisor password'}</Table.Td>
                <Table.Td><Text size="xs">{s.ref}</Text></Table.Td>
                <Table.Td><Text size="xs">{formatIst(s.created_at)}{s.superseded_at && ` · replaced ${formatIst(s.superseded_at)}`}</Text></Table.Td>
                <Table.Td>{canRead && !s.superseded_at && <Button size="xs" variant="default" onClick={() => setRevealing(s.id)}>Reveal…</Button>}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
      <Modal opened={!!revealing || bios} onClose={close} title={bios ? 'Generate a BIOS supervisor password' : 'Reveal escrowed secret'}>
        {value ? (
          <Stack>
            <Code block fz="lg" ta="center">{value}</Code>
            <Text size="xs" c="dimmed">This reveal is recorded in the audit log with your reason.</Text>
            <Button onClick={close}>Done</Button>
          </Stack>
        ) : (
          <Stack>
            {bios && <Select label="OEM" data={[{ value: 'dell', label: 'Dell' }, { value: 'hp', label: 'HP' }, { value: 'lenovo', label: 'Lenovo' }]} value={oem} onChange={setOem} />}
            {bios && <Text size="xs">Generating replaces the previous BIOS password record. Set it on the laptop straight away, following the runbook.</Text>}
            <Textarea label="Reason (recorded in the audit log)" description="At least 10 characters." value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize />
            {(reveal.error || generate.error) && <StepUpHint error={reveal.error ?? generate.error} />}
            <Button onClick={() => (bios ? generate.mutate() : reveal.mutate())} disabled={reason.trim().length < 10 || (bios && !oem)} loading={reveal.isPending || generate.isPending}>
              {bios ? 'Generate' : 'Reveal'}
            </Button>
          </Stack>
        )}
      </Modal>
    </Paper>
  );
}

/** Platform kill switch: tells every agent, through a signed statement, to stop enforcing Vendor Lock (an emergency brake). */
export function LockKillSwitch() {
  const qc = useQueryClient();
  const state = useQuery({ queryKey: ['lock-kill-switch'], queryFn: async () => (await api.GET('/v1/platform/lock-kill-switch')).data! });
  const [reason, setReason] = useState('');
  const set = useMutation({
    mutationFn: async (active: boolean) => (await api.POST('/v1/platform/lock-kill-switch', { body: { active, reason } })).data!,
    onSuccess: () => { setReason(''); void qc.invalidateQueries({ queryKey: ['lock-kill-switch'] }); },
  });
  const s = state.data;
  return (
    <Stack maw={720}>
      <PageHeader title="Vendor Lock kill switch" description="An emergency brake for the whole platform: stops every Vendor Lock on every device at the next report." />
      <Text size="sm">Use this if Vendor Lock misbehaves across tenants. While it is on, every agent stops enforcing locks and check-in deadlines at its next
        heartbeat and the sign-in screen goes back to normal. Lock records stay as they are. Turning it off resumes enforcement.</Text>
      {state.error && <ErrorBox error={state.error} />}
      {s && (
        <Alert color={s.active ? 'red' : 'green'} title={s.active ? 'ON: enforcement stopped on all devices' : 'Off: Vendor Lock enforced normally'}>
          {s.set_at ? `Last changed ${formatIst(s.set_at)}${s.reason ? `: ${s.reason}` : ''} (statement #${s.seq}).` : 'Never changed.'}
        </Alert>
      )}
      <Textarea label="Reason (recorded in the audit log)" description="At least 10 characters." value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize />
      {set.error && <StepUpHint error={set.error} />}
      {s && <Button color={s.active ? 'green' : 'red'} disabled={reason.trim().length < 10} loading={set.isPending} onClick={() => set.mutate(!s.active)}>
        {s.active ? 'Turn off (resume enforcement)' : 'Turn on (stop enforcement everywhere)'}
      </Button>}
    </Stack>
  );
}
