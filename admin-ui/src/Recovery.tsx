import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Alert, Anchor, Badge, Button, Group, Modal, Paper, Select, Stack, Table, Text, TextInput, Textarea, Timeline, Title } from '@mantine/core';
import { api } from './api/client';
import { ErrorBox } from './ErrorBox';
import { PageHeader } from './ui';
import { label, StateBadge } from './Commands';
import { formatIst } from './time';

/**
 * Recovery Cases: a record for people. Opening or updating a case never sends anything to a device; any command is
 * requested separately in the Command Center with its own checks and approval. Overdue references come from the CRM
 * and are shown for context only.
 */
export function RecoveryCases({ perms, onOpenDevice }: { perms: Set<string>; onOpenDevice: (id: string) => void }) {
  const [status, setStatus] = useState<string | null>('open');
  const [openId, setOpenId] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const cases = useQuery({
    queryKey: ['recovery', status],
    queryFn: async () => (await api.GET('/v1/recovery-cases', { params: { query: { status: status ?? undefined } } })).data!,
  });
  const overdue = useQuery({ queryKey: ['overdue-refs'], queryFn: async () => (await api.GET('/v1/contracts/overdue-cases')).data! });
  if (openId) return <CaseDetail id={openId} perms={perms} onBack={() => setOpenId(null)} onOpenDevice={onOpenDevice} />;

  return (
    <Stack>
      <Group justify="space-between">
        <PageHeader title="Recovery cases" description="Devices that need to come back: overdue, not returned, lost or stolen. A case is a record for people to work on; it never acts on the device by itself." />
        {perms.has('recovery_write') && <Button onClick={() => setCreating(true)}>Open a case</Button>}
      </Group>
      <Select label="Status" w={220} clearable data={['open', 'under_review', 'closed'].map((s) => ({ value: s, label: label(s) }))} value={status} onChange={setStatus} />
      {cases.error && <ErrorBox error={cases.error} />}
      <Table highlightOnHover>
        <Table.Thead>
          <Table.Tr><Table.Th>Opened (IST)</Table.Th><Table.Th>Device</Table.Th><Table.Th>Contract</Table.Th><Table.Th>CRM case ref</Table.Th><Table.Th>Status</Table.Th><Table.Th>Disposition</Table.Th></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {cases.data?.map((c) => (
            <Table.Tr key={c.id} onClick={() => setOpenId(c.id)} style={{ cursor: 'pointer' }}>
              <Table.Td>{formatIst(c.created_at)}</Table.Td>
              <Table.Td>{c.asset_id}</Table.Td>
              <Table.Td>{c.erp_contract_id ?? '—'}</Table.Td>
              <Table.Td>{c.erp_case_ref ?? '—'}</Table.Td>
              <Table.Td><Badge variant="light" color={c.status === 'closed' ? 'gray' : 'blue'}>{label(c.status)}</Badge></Table.Td>
              <Table.Td>{c.disposition ?? ''}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>

      <Paper p="lg">
        <Title order={5} mb="xs">Overdue references from the CRM</Title>
        <Text size="sm" c="dimmed" mb="xs">For context only. RDC takes no action on these: no command, notice or lock is created from them.</Text>
        {overdue.error && <ErrorBox error={overdue.error} />}
        <Table>
          <Table.Thead><Table.Tr><Table.Th>Contract</Table.Th><Table.Th>Customer</Table.Th><Table.Th>CRM case ref</Table.Th><Table.Th>Status</Table.Th><Table.Th>Reported (IST)</Table.Th></Table.Tr></Table.Thead>
          <Table.Tbody>
            {overdue.data?.map((k) => (
              <Table.Tr key={k.id}>
                <Table.Td>{k.erp_contract_id}</Table.Td><Table.Td>{k.customer_name}</Table.Td><Table.Td>{k.erp_overdue_case_ref}</Table.Td>
                <Table.Td>{k.overdue_case_status}</Table.Td><Table.Td>{formatIst(k.overdue_case_at)}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Paper>
      <NewCase opened={creating} onClose={() => setCreating(false)} onCreated={(id) => { setCreating(false); setOpenId(id); }} />
    </Stack>
  );
}

function NewCase({ opened, onClose, onCreated }: { opened: boolean; onClose: () => void; onCreated: (id: string) => void }) {
  const [asset, setAsset] = useState('');
  const [caseRef, setCaseRef] = useState('');
  const [reason, setReason] = useState('');
  const qc = useQueryClient();
  const found = useQuery({
    queryKey: ['devices', 'search', asset], enabled: opened && asset.trim().length >= 3,
    queryFn: async () => (await api.GET('/v1/devices', { params: { query: { q: asset.trim(), limit: 5 } } })).data!,
  });
  const device = found.data?.items.length === 1 ? found.data.items[0] : undefined;
  const create = useMutation({
    mutationFn: async () => (await api.POST('/v1/recovery-cases', {
      body: { device_id: device!.id, contract_id: null, erp_case_ref: caseRef.trim() || null, reason },
    })).data!,
    onSuccess: (c) => { void qc.invalidateQueries({ queryKey: ['recovery'] }); onCreated(c.id); },
  });
  return (
    <Modal opened={opened} onClose={onClose} title="Open a recovery case">
      <Stack>
        <TextInput label="Asset ID or serial" value={asset} onChange={(e) => setAsset(e.currentTarget.value)}
          description={device ? `${device.rentfoxxy_asset_id} · ${device.model} · ${label(device.lifecycle_state)}` : 'Type at least 3 characters'} />
        <TextInput label="CRM case reference (optional)" value={caseRef} onChange={(e) => setCaseRef(e.currentTarget.value)} />
        <Textarea label="Why (first note)" value={reason} onChange={(e) => setReason(e.currentTarget.value)} required />
        {create.error && <ErrorBox error={create.error} />}
        <Button onClick={() => create.mutate()} disabled={!device || reason.trim().length < 10} loading={create.isPending}>Open case</Button>
      </Stack>
    </Modal>
  );
}

function CaseDetail({ id, perms, onBack, onOpenDevice }: { id: string; perms: Set<string>; onBack: () => void; onOpenDevice: (id: string) => void }) {
  const qc = useQueryClient();
  const c = useQuery({ queryKey: ['recovery-case', id], queryFn: async () => (await api.GET('/v1/recovery-cases/{id}', { params: { path: { id } } })).data! });
  const deviceId = c.data?.device_id;
  const commands = useQuery({
    queryKey: ['commands', 'device', deviceId], enabled: !!deviceId && perms.has('command_read'),
    queryFn: async () => (await api.GET('/v1/commands', { params: { query: { device_id: deviceId, limit: 50 } } })).data!,
  });
  const [note, setNote] = useState('');
  const [closing, setClosing] = useState<{ disposition: string; reason: string } | null>(null);
  const refresh = () => void qc.invalidateQueries({ queryKey: ['recovery-case', id] });
  const addNote = useMutation({
    mutationFn: async () => (await api.POST('/v1/recovery-cases/{id}/notes', { params: { path: { id } }, body: { body: note } })).data!,
    onSuccess: () => { setNote(''); refresh(); },
  });
  const setStatus = useMutation({
    mutationFn: async (b: { status: string; disposition: string | null; reason: string }) =>
      (await api.POST('/v1/recovery-cases/{id}/status', { params: { path: { id } }, body: b })).data!,
    onSuccess: () => { setClosing(null); refresh(); void qc.invalidateQueries({ queryKey: ['recovery'] }); },
  });
  if (c.error) return <ErrorBox error={c.error} />;
  const d = c.data;
  if (!d) return null;
  const open = d.status !== 'closed';
  const write = perms.has('recovery_write') && open;
  const notices = commands.data?.items.filter((x) => x.type === 'show_notice') ?? [];

  return (
    <Stack>
      <Anchor component="button" size="sm" onClick={onBack}>← Recovery Cases</Anchor>
      <Group justify="space-between">
        <Title order={3}>Case for <Anchor onClick={() => onOpenDevice(d.device_id)}>{d.asset_id}</Anchor></Title>
        <Badge size="lg" variant="light">{label(d.status)}</Badge>
      </Group>
      <Text size="sm">Contract {d.erp_contract_id ?? '—'} · CRM case ref {d.erp_case_ref ?? '—'} · opened {formatIst(d.created_at)}
        {d.disposition && ` · disposition: ${d.disposition}`}</Text>
      <Paper p="lg">
        <Title order={5} mb="sm">Notes (append-only)</Title>
        <Timeline bulletSize={12}>
          {d.notes?.map((n) => (
            <Timeline.Item key={n.id} title={formatIst(n.created_at)}>
              <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>{n.body}</Text>
            </Timeline.Item>
          ))}
        </Timeline>
        {write && (
          <Group align="flex-end" mt="md">
            <Textarea label="Add a note" value={note} onChange={(e) => setNote(e.currentTarget.value)} autosize w={480} />
            <Button onClick={() => addNote.mutate()} disabled={!note.trim()} loading={addNote.isPending}>Add</Button>
          </Group>
        )}
        {addNote.error && <ErrorBox error={addNote.error} />}
      </Paper>
      <Paper p="lg">
        <Title order={5} mb="xs">Linked commands and notices</Title>
        <Text size="sm" c="dimmed" mb="xs">Requested separately in the Command Center. {notices.length} notice(s) sent to this device.</Text>
        <Table>
          <Table.Tbody>
            {commands.data?.items.map((x) => (
              <Table.Tr key={x.id}><Table.Td>{formatIst(x.created_at)}</Table.Td><Table.Td>{label(x.type)}</Table.Td><Table.Td><StateBadge state={x.state} /></Table.Td></Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Paper>
      {write && (
        <Group>
          {d.status === 'open' && (
            <Button variant="default" onClick={() => setStatus.mutate({ status: 'under_review', disposition: null, reason: 'moved to review from the case page' })}>
              Mark under review
            </Button>
          )}
          <Button onClick={() => setClosing({ disposition: '', reason: '' })}>Close case…</Button>
        </Group>
      )}
      {setStatus.error && <ErrorBox error={setStatus.error} />}
      <Modal opened={!!closing} onClose={() => setClosing(null)} title="Close case">
        {closing && (
          <Stack>
            <Select label="Disposition" data={['returned', 'resolved_with_customer', 'written_off', 'other'].map((v) => ({ value: v, label: label(v) }))}
              value={closing.disposition || null} onChange={(v) => setClosing({ ...closing, disposition: v ?? '' })} required />
            <Textarea label="Reason" value={closing.reason} onChange={(e) => setClosing({ ...closing, reason: e.currentTarget.value })} required />
            <Alert color="gray">Closing changes nothing on the device.</Alert>
            <Button onClick={() => setStatus.mutate({ status: 'closed', disposition: closing.disposition, reason: closing.reason })}
              disabled={!closing.disposition || closing.reason.trim().length < 10}>Close case</Button>
          </Stack>
        )}
      </Modal>
    </Stack>
  );
}
