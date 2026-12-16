import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Alert, Badge, Button, Group, Modal, NumberInput, Select, SimpleGrid, Stack, Table, Text, Textarea, TextInput } from '@mantine/core';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { Compliance } from './Tracking';
import { PageHeader } from './ui';
import { CustomerFlags, NoticeTemplates } from './Notices';
import { Stat, label } from './Commands';
import { formatIst } from './time';

/** Fleet Overview v1: headline numbers only; each tile is a count the operator can act on. */
export function FleetOverview({ canReadDevices }: { canReadDevices: boolean }) {
  const f = useQuery({ queryKey: ['fleet'], queryFn: async () => (await api.GET('/v1/fleet/summary')).data!, refetchInterval: 30_000 });
  if (f.error) return <ErrorBox error={f.error} />;
  const d = f.data;
  if (!d) return null;
  const pct = (v: number | null | undefined) => (v == null ? '—' : `${v}%`);
  const secs = (v: number | null | undefined) => (v == null ? '—' : `${v.toFixed(1)} s`);
  return (
    <Stack>
      <PageHeader title="Fleet overview" description="The headline numbers for all your devices. Reporting status comes only from the agent's regular reports." />
      <Text size="xs" c="dimmed">Data as of {formatIst(d.as_of)}. A laptop that misses reports is shown as such: it may be off, asleep or offline, never more than that.</Text>
      <SimpleGrid cols={{ base: 2, md: 4 }}>
        <Stat name="Devices" value={String(d.total)} hint={`${d.enrolled} with the agent installed`} />
        <Stat name="Online" value={String(d.online)} />
        <Stat name="Missed recent reports" value={String(d.stale)} />
        <Stat name="Silent for over 24 hours" value={String(d.offline)} hint={`${d.never_seen} never reported`} />
        <Stat name="Open security alerts" value={String(d.open_alerts)} />
        <Stat name="On current policy" value={d.policy_version === 0 ? '—' : `${d.on_current_policy}`} hint={d.policy_version === 0 ? 'No policy published' : `policy version ${d.policy_version}`} />
        <Stat name="Handed-over devices with the agent" value={pct(d.enrollment_rate_percent)} hint={`${d.dispatched_enrolled} of ${d.dispatched}`} />
        <Stat name="Open recovery cases" value={String(d.open_recovery_cases)} />
        <Stat name="Overdue accounts in your CRM" value={String(d.open_overdue_case_refs)} />
        <Stat name="Commands, last 24 h" value={String(d.commands24h)} hint={`${d.failed_commands24h} failed (${pct(d.failed_rate_percent)})`} />
        <Stat name="Command delivery (typical / slowest 5%)" value={`${secs(d.receipt_p50_seconds)} / ${secs(d.receipt_p95_seconds)}`} />
      </SimpleGrid>
      {canReadDevices && <Compliance />}
    </Stack>
  );
}

type Policy = Schemas['PolicyDto'];

/** Policy Manager v1: drafts, two-person publish, retire. Published policies are immutable. */
export function PolicyManager({ me, perms }: { me: Schemas['MeDto']; perms: Set<string> }) {
  const qc = useQueryClient();
  const list = useQuery({ queryKey: ['policies'], queryFn: async () => (await api.GET('/v1/policies')).data! });
  const [action, setAction] = useState<{ policy: Policy; kind: 'publish' | 'retire' } | null>(null);
  const [reason, setReason] = useState('');
  const act = useMutation({
    mutationFn: async () => {
      const opts = { params: { path: { id: action!.policy.id } }, body: { reason } };
      return action!.kind === 'publish'
        ? (await api.POST('/v1/policies/{id}/publish', opts)).data!
        : (await api.POST('/v1/policies/{id}/retire', opts)).data!;
    },
    onSuccess: () => { setAction(null); setReason(''); void qc.invalidateQueries({ queryKey: ['policies'] }); },
  });
  const settings = (p: Policy) => [
    p.settings.heartbeat_interval_seconds != null && `heartbeat every ${p.settings.heartbeat_interval_seconds / 60} min`,
    p.settings.lock_allowed != null && (p.settings.lock_allowed ? 'lock allowed' : 'lock disabled'),
  ].filter(Boolean).join(', ') || 'no settings';
  return (
    <Stack>
      <Group justify="space-between">
        <PageHeader title="Policies and notices" description="Settings sent to devices and the approved wording of on-screen messages. Changes need a second person to publish." />
        {perms.has('policy_draft') && <NewPolicy />}
      </Group>
      <Text size="sm" c="dimmed">
        Current policy version {list.data?.current_version ?? '—'}. Device settings override customer settings, which override global. A policy can only
        narrow what the customer allows: lock also needs the customer's consent flag. Agents refuse commands signed under an older policy version.
      </Text>
      {list.error && <ErrorBox error={list.error} />}
      <Table highlightOnHover>
        <Table.Thead>
          <Table.Tr><Table.Th>Name</Table.Th><Table.Th>Version</Table.Th><Table.Th>Scope</Table.Th><Table.Th>Settings</Table.Th><Table.Th>Ring</Table.Th><Table.Th>Status</Table.Th><Table.Th /></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {list.data?.items.map((p) => (
            <Table.Tr key={p.id}>
              <Table.Td>{p.name}</Table.Td>
              <Table.Td>{p.version || '—'}</Table.Td>
              <Table.Td>{p.scope}{p.scope_target_id && ` ${p.scope_target_id.slice(0, 8)}`}</Table.Td>
              <Table.Td>{settings(p)}</Table.Td>
              <Table.Td>{p.rollout_ring}</Table.Td>
              <Table.Td><Badge color={p.status === 'published' ? 'green' : p.status === 'draft' ? 'yellow' : 'gray'} variant="light">{p.status}</Badge></Table.Td>
              <Table.Td>
                {perms.has('policy_publish') && p.status === 'draft' && (
                  p.created_by === me.id
                    ? <Text size="xs" c="dimmed">You drafted this; another person must publish it.</Text>
                    : <Button size="xs" onClick={() => setAction({ policy: p, kind: 'publish' })}>Publish…</Button>
                )}
                {perms.has('policy_publish') && p.status === 'published' && (
                  <Button size="xs" variant="default" onClick={() => setAction({ policy: p, kind: 'retire' })}>Retire…</Button>
                )}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      <Modal opened={!!action} onClose={() => { setAction(null); act.reset(); }} title={action && `${action.kind === 'publish' ? 'Publish' : 'Retire'} ${action.policy.name}`}>
        <Stack>
          {action?.kind === 'publish' && <Alert color="blue">Publishing replaces the published policy for the same scope and reaches devices at their next heartbeat.</Alert>}
          <Textarea label="Reason" description="At least 10 characters." value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize />
          {act.error && <ErrorBox error={act.error} />}
          <Button onClick={() => act.mutate()} disabled={reason.trim().length < 10} loading={act.isPending}>Confirm</Button>
        </Stack>
      </Modal>
      <NoticeTemplates me={me} perms={perms} />
      <CustomerFlags perms={perms} />
    </Stack>
  );
}

function NewPolicy() {
  const qc = useQueryClient();
  const [open, setOpen] = useState(false);
  const [name, setName] = useState('');
  const [scope, setScope] = useState<string | null>('global');
  const [target, setTarget] = useState('');
  const [interval, setInterval] = useState<number | string>('');
  const [lock, setLock] = useState<string | null>('inherit');
  const [ring, setRing] = useState<string | null>('canary');
  const [reason, setReason] = useState('');
  const create = useMutation({
    mutationFn: async () => (await api.POST('/v1/policies', {
      body: {
        name, scope: scope!, scope_target_id: scope === 'global' ? null : target, rollout_ring: ring!, reason,
        settings: { heartbeat_interval_seconds: interval === '' ? null : Number(interval) * 60, lock_allowed: lock === 'inherit' ? null : lock === 'allowed' },
      },
    })).data!,
    onSuccess: () => { setOpen(false); void qc.invalidateQueries({ queryKey: ['policies'] }); },
  });
  return (
    <>
      <Button onClick={() => setOpen(true)}>New draft…</Button>
      <Modal opened={open} onClose={() => setOpen(false)} title="New policy draft">
        <Stack>
          <TextInput label="Name" value={name} onChange={(e) => setName(e.currentTarget.value)} required />
          <Select label="Scope" data={['global', 'customer', 'device'].map((s) => ({ value: s, label: label(s) }))} value={scope} onChange={setScope} />
          {scope !== 'global' && <TextInput label={`${label(scope ?? '')} ID`} value={target} onChange={(e) => setTarget(e.currentTarget.value)} required />}
          <NumberInput label="Heartbeat interval (minutes)" description="5–15. Empty = inherit." min={5} max={15} value={interval} onChange={setInterval} />
          <Select label="Lock" value={lock} onChange={setLock}
            data={[{ value: 'inherit', label: 'Inherit' }, { value: 'disabled', label: 'Disable lock' }, { value: 'allowed', label: 'Allow (still needs customer consent)' }]} />
          <Select label="Rollout ring" data={['canary', 'pilot', 'broad']} value={ring} onChange={setRing} />
          <Textarea label="Reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize />
          {create.error && <ErrorBox error={create.error} />}
          <Button onClick={() => create.mutate()} disabled={!name || reason.trim().length < 10} loading={create.isPending}>Save draft</Button>
        </Stack>
      </Modal>
    </>
  );
}
