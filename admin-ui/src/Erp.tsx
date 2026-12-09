import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Alert, Badge, Button, Code, Group, Modal, Paper, SegmentedControl, Select, Stack, Table, Text, Textarea, Title } from '@mantine/core';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { PageHeader } from './ui';
import { label } from './Commands';
import { formatIst } from './time';

const secs = (v: number | null | undefined) => (v == null ? 'none waiting' : v < 120 ? `${v.toFixed(0)} s` : `${(v / 60).toFixed(0)} min`);

/** ERP Sync: inbox/outbox status, lag, dead letters (replay), reconciliation mismatches (mark reviewed). */
export function ErpSync({ perms }: { perms: Set<string> }) {
  const qc = useQueryClient();
  const [direction, setDirection] = useState<'inbox' | 'outbox'>('inbox');
  const [status, setStatus] = useState<string | null>('dead_lettered');
  const [replaying, setReplaying] = useState<Schemas['ErpMessageDto'] | null>(null);
  const [reviewing, setReviewing] = useState<Schemas['MismatchDto'] | null>(null);
  const [reason, setReason] = useState('');
  const manage = perms.has('erp_sync_manage');
  const summary = useQuery({ queryKey: ['erp-status'], refetchInterval: 15_000, queryFn: async () => (await api.GET('/v1/erp/sync/status')).data! });
  const messages = useQuery({
    queryKey: ['erp-messages', direction, status],
    queryFn: async () => (await api.GET('/v1/erp/sync/messages', { params: { query: { direction, status: status ?? undefined, limit: 200 } } })).data!,
  });
  const mismatches = useQuery({
    queryKey: ['erp-mismatches'], queryFn: async () => (await api.GET('/v1/erp/sync/mismatches', { params: { query: { status: 'open' } } })).data!,
  });
  const refresh = () => ['erp-status', 'erp-messages', 'erp-mismatches'].forEach((k) => void qc.invalidateQueries({ queryKey: [k] }));
  const replay = useMutation({
    mutationFn: async () => {
      const opts = { params: { path: { id: replaying!.message_id } }, body: { reason } };
      return replaying!.direction === 'inbox'
        ? (await api.POST('/v1/erp/sync/inbox/{id}/replay', opts)).data!
        : (await api.POST('/v1/erp/sync/outbox/{id}/replay', opts)).data!;
    },
    onSuccess: () => { setReplaying(null); setReason(''); refresh(); },
  });
  const review = useMutation({
    mutationFn: async () => (await api.POST('/v1/erp/sync/mismatches/{id}/review', { params: { path: { id: reviewing!.id } }, body: { reason } })).data!,
    onSuccess: () => { setReviewing(null); setReason(''); refresh(); },
  });
  const reconcile = useMutation({ mutationFn: async () => (await api.POST('/v1/erp/sync/reconcile')).data!, onSuccess: refresh });
  const s = summary.data;

  return (
    <Stack>
      <Group justify="space-between">
        <PageHeader title="CRM / ERP sync" description="Keeps devices, customers and contracts in step with your CRM. Differences are shown for a person to fix; nothing is changed automatically." />
        {s && <Text size="sm" c="dimmed">Data as of {formatIst(s.as_of)}</Text>}
      </Group>
      {summary.error && <ErrorBox error={summary.error} />}
      {s && (
        <Group align="stretch">
          <Tile name="From CRM (inbox)" lines={[`waiting: ${secs(s.inbox_lag_seconds)}`, ...Object.entries(s.inbox).map(([k, v]) => `${label(k)}: ${v}`)]} />
          <Tile name="To CRM (outbox)" lines={[`waiting: ${secs(s.outbox_lag_seconds)}`, ...Object.entries(s.outbox).map(([k, v]) => `${label(k)}: ${v}`)]} />
          <Tile name="Reconciliation" lines={[
            s.crm_configured ? `last run ${formatIst(s.last_reconciled_at)}` : 'CRM endpoint not configured',
            `checked: ${s.last_reconcile_checked ?? '—'}`, `open mismatches: ${s.open_mismatches}`,
            ...(s.last_reconcile_error ? [`last error: ${s.last_reconcile_error}`] : []),
          ]} />
        </Group>
      )}

      <Paper p="lg">
        <Group justify="space-between" mb="xs">
          <Title order={5}>Messages</Title>
          <Group>
            <SegmentedControl size="xs" value={direction} onChange={(v) => setDirection(v as 'inbox' | 'outbox')}
              data={[{ value: 'inbox', label: 'From CRM' }, { value: 'outbox', label: 'To CRM' }]} />
            <Select size="xs" w={180} clearable placeholder="any status" value={status} onChange={setStatus}
              data={(direction === 'inbox' ? ['received', 'processed', 'failed', 'dead_lettered'] : ['pending', 'delivered', 'failed', 'dead_lettered'])
                .map((v) => ({ value: v, label: label(v) }))} />
          </Group>
        </Group>
        {messages.error && <ErrorBox error={messages.error} />}
        <Table highlightOnHover>
          <Table.Thead>
            <Table.Tr><Table.Th>Occurred (IST)</Table.Th><Table.Th>Type</Table.Th><Table.Th>Status</Table.Th><Table.Th>Attempts</Table.Th><Table.Th>Error</Table.Th><Table.Th /></Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {messages.data?.map((m) => (
              <Table.Tr key={m.message_id}>
                <Table.Td>{formatIst(m.occurred_at)}</Table.Td>
                <Table.Td>{m.type}</Table.Td>
                <Table.Td><Badge variant="light" color={m.status === 'dead_lettered' ? 'red' : m.status === 'failed' ? 'orange' : 'gray'}>{label(m.status)}</Badge>
                  {m.outcome === 'stale' && <Badge ml={4} variant="outline" color="gray">older than current state</Badge>}</Table.Td>
                <Table.Td>{m.attempts}</Table.Td>
                <Table.Td>{m.last_error}</Table.Td>
                <Table.Td>{manage && m.status === 'dead_lettered' && <Button size="xs" variant="light" onClick={() => setReplaying(m)}>Replay…</Button>}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Paper>

      <Paper p="lg">
        <Group justify="space-between" mb="xs">
          <Title order={5}>Reconciliation mismatches</Title>
          {manage && <Button size="xs" variant="default" onClick={() => reconcile.mutate()} loading={reconcile.isPending}>Run now</Button>}
        </Group>
        <Text size="sm" c="dimmed" mb="xs">Differences between the CRM and RDC. Nothing is corrected automatically: fix the source, then mark reviewed.</Text>
        {mismatches.error && <ErrorBox error={mismatches.error} />}
        <Table highlightOnHover>
          <Table.Thead><Table.Tr><Table.Th>Asset</Table.Th><Table.Th>Difference</Table.Th><Table.Th>CRM</Table.Th><Table.Th>RDC</Table.Th><Table.Th>Seen (IST)</Table.Th><Table.Th /></Table.Tr></Table.Thead>
          <Table.Tbody>
            {mismatches.data?.map((m) => (
              <Table.Tr key={m.id}>
                <Table.Td>{m.asset_id}</Table.Td><Table.Td>{label(m.kind)}</Table.Td><Table.Td>{m.crm_value}</Table.Td><Table.Td>{m.rdc_value}</Table.Td>
                <Table.Td>{formatIst(m.last_seen_at)}</Table.Td>
                <Table.Td>{manage && <Button size="xs" variant="light" onClick={() => setReviewing(m)}>Mark reviewed…</Button>}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Paper>

      <Modal opened={!!replaying || !!reviewing} onClose={() => { setReplaying(null); setReviewing(null); }}
        title={replaying ? 'Replay dead letter' : 'Mark mismatch reviewed'} size="lg">
        <Stack>
          {replaying && <Code block>{JSON.stringify(replaying.payload, null, 2)}</Code>}
          {replaying && <Alert color="blue">The event is applied again exactly as the CRM sent it. Fix the data that made it fail first.</Alert>}
          <Textarea label="Reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} required />
          {(replay.error || review.error) && <ErrorBox error={replay.error ?? review.error} />}
          <Button disabled={reason.trim().length < 10} loading={replay.isPending || review.isPending}
            onClick={() => (replaying ? replay.mutate() : review.mutate())}>Confirm</Button>
        </Stack>
      </Modal>
    </Stack>
  );
}

function Tile({ name, lines }: { name: string; lines: string[] }) {
  return (
    <Paper p="md" miw={220}>
      <Text fw={600} size="sm">{name}</Text>
      {lines.map((l) => <Text key={l} size="sm">{l}</Text>)}
    </Paper>
  );
}
