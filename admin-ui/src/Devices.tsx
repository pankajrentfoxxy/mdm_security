import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Anchor, Badge, Button, Checkbox, Code, CopyButton, Grid, Group, Modal, Paper, Select, SimpleGrid, Stack, Table, Text, TextInput, Textarea, Title,
} from '@mantine/core';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { HeartbeatTimeline } from './HeartbeatTimeline';
import { RequestCommand } from './Commands';
import { DeviceProtection } from './Protection';
import { DeviceEscrow, DeviceLocks } from './VendorLock';
import { formatIst } from './time';

// Neutral wording only: presence describes missed heartbeats, never theft or intent.
const presenceLabel: Record<string, { label: string; color: string }> = {
  online: { label: 'Online', color: 'green' },
  stale: { label: 'Missed heartbeats', color: 'yellow' },
  offline: { label: 'No heartbeat for 24 h+', color: 'gray' },
  never_seen: { label: 'Never seen', color: 'gray' },
};

export function PresenceBadge({ presence }: { presence: string }) {
  const p = presenceLabel[presence] ?? { label: presence, color: 'gray' };
  return <Badge color={p.color} variant="light">{p.label}</Badge>;
}

const label = (s: string) => s.replaceAll('_', ' ');

export function DeviceList({ canRegister, onOpen }: { canRegister: boolean; onOpen: (id: string) => void }) {
  const [presence, setPresence] = useState<string | null>(null);
  const [q, setQ] = useState('');
  const [registering, setRegistering] = useState(false);
  const devices = useQuery({
    queryKey: ['devices', presence, q],
    queryFn: async () => (await api.GET('/v1/devices', { params: { query: { presence: presence ?? undefined, q: q || undefined, limit: 200 } } })).data!,
  });

  return (
    <Stack>
      <Group justify="space-between">
        <Title order={3}>Devices</Title>
        {canRegister && <Button onClick={() => setRegistering(true)}>Register device</Button>}
      </Group>
      <Group>
        <TextInput label="Serial or asset ID" placeholder="starts with…" value={q} onChange={(e) => setQ(e.currentTarget.value)} />
        <Select label="Presence" clearable value={presence} onChange={setPresence}
          data={Object.entries(presenceLabel).map(([value, p]) => ({ value, label: p.label }))} />
      </Group>
      {devices.error && <ErrorBox error={devices.error} />}
      <Table striped highlightOnHover>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Asset ID</Table.Th><Table.Th>Serial</Table.Th><Table.Th>Model</Table.Th><Table.Th>Lifecycle</Table.Th>
            <Table.Th>Presence</Table.Th><Table.Th>Last heartbeat (IST)</Table.Th><Table.Th>Enrolled</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {devices.data?.items.map((d) => (
            <Table.Tr key={d.id}>
              <Table.Td><Anchor component="button" onClick={() => onOpen(d.id)}>{d.rentfoxxy_asset_id}</Anchor></Table.Td>
              <Table.Td>{d.serial_number}</Table.Td>
              <Table.Td>{d.manufacturer} {d.model}</Table.Td>
              <Table.Td>{label(d.lifecycle_state)}{d.business_critical && <Badge ml="xs" variant="outline">business critical</Badge>}</Table.Td>
              <Table.Td><PresenceBadge presence={d.presence} /></Table.Td>
              <Table.Td>{formatIst(d.last_seen_at)}</Table.Td>
              <Table.Td>{d.enrolled ? 'Yes' : 'No'}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {devices.data?.next_cursor && <Text size="sm" c="dimmed">Showing the first 200. Narrow the search to see more.</Text>}
      <RegisterDevice opened={registering} onClose={() => setRegistering(false)} />
    </Stack>
  );
}

function RegisterDevice({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  const qc = useQueryClient();
  const [form, setForm] = useState({ rentfoxxy_asset_id: '', serial_number: '', manufacturer: '', model: '', business_critical: false });
  const set = (k: keyof typeof form) => (e: React.ChangeEvent<HTMLInputElement>) => setForm({ ...form, [k]: e.currentTarget.value });
  const register = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices', { body: { ...form, reason: null } })).data!,
    onSuccess: () => { void qc.invalidateQueries({ queryKey: ['devices'] }); onClose(); },
  });
  return (
    <Modal opened={opened} onClose={onClose} title="Register device">
      <Stack>
        <TextInput label="RentFoxxy asset ID" required value={form.rentfoxxy_asset_id} onChange={set('rentfoxxy_asset_id')} />
        <TextInput label="Serial number (BIOS)" required value={form.serial_number} onChange={set('serial_number')} />
        <TextInput label="Manufacturer" required value={form.manufacturer} onChange={set('manufacturer')} />
        <TextInput label="Model" required value={form.model} onChange={set('model')} />
        <Checkbox label="Business critical" checked={form.business_critical}
          onChange={(e) => setForm({ ...form, business_critical: e.currentTarget.checked })} />
        {register.error && <ErrorBox error={register.error} />}
        <Button loading={register.isPending} onClick={() => register.mutate()}>Register</Button>
      </Stack>
    </Modal>
  );
}

function Field({ name, value }: { name: string; value: React.ReactNode }) {
  return (
    <div>
      <Text size="xs" c="dimmed">{name}</Text>
      <Text size="sm">{value ?? '—'}</Text>
    </div>
  );
}

type Inventory = {
  bios_version?: string; cpu?: string; ram_bytes?: number; secure_boot?: string; tpm?: { present: boolean; version?: string | null };
  bitlocker_volumes?: { mount_point: string; protection: string }[]; disks?: { model?: string; size_bytes: number }[];
  domain_joined?: boolean; entra_joined?: boolean; mdm_enrolled?: boolean | null; user_logged_on?: boolean;
};

const gb = (b?: number | null) => (b ? `${Math.round(b / 1e9)} GB` : '—');
const yesNo = (v?: boolean | null) => (v === undefined || v === null ? 'Unknown' : v ? 'Yes' : 'No');

export function DeviceDetail({ id, perms, onBack }: { id: string; perms: Set<string>; onBack: () => void }) {
  const detail = useQuery({ queryKey: ['device', id], queryFn: async () => (await api.GET('/v1/devices/{id}', { params: { path: { id } } })).data! });
  const timeline = useQuery({
    queryKey: ['device', id, 'heartbeats'],
    queryFn: async () => (await api.GET('/v1/devices/{id}/heartbeats', { params: { path: { id }, query: { hours: 48 } } })).data!,
  });
  if (detail.error) return <ErrorBox error={detail.error} />;
  const d = detail.data;
  if (!d) return null;
  const inv = (d.latest_inventory ?? null) as Inventory | null;
  const hb = d.latest_heartbeat;

  return (
    <Stack>
      <Anchor component="button" onClick={onBack} size="sm">← Devices</Anchor>
      <Group justify="space-between" align="flex-end">
        <div>
          <Title order={3}>{d.rentfoxxy_asset_id}</Title>
          <Text c="dimmed">{d.manufacturer} {d.model} · serial {d.serial_number}</Text>
        </div>
        <Group>
          <PresenceBadge presence={d.presence} />
          <Badge variant="outline">{label(d.lifecycle_state)}</Badge>
          {d.open_alerts > 0 && <Badge color="orange">{d.open_alerts} open alerts</Badge>}
          <RequestCommand device={d} perms={perms} />
        </Group>
      </Group>
      <Text size="xs" c="dimmed">Data as of {formatIst(d.as_of)}</Text>

      {hb && !hb.os_supported && (
        <Alert color="yellow" title="Unsupported OS build">{hb.os_edition} {hb.os_build} is below the supported minimum. The device is not blocked.</Alert>
      )}

      <DeviceProtection device={d} perms={perms} />
      <SimpleGrid cols={{ base: 1, md: 2 }}>
        <DeviceLocks device={d} perms={perms} />
        <DeviceEscrow device={d} perms={perms} />
      </SimpleGrid>

      <Paper withBorder p="md">
        <Title order={5} mb="xs">Heartbeats, last 48 hours</Title>
        <Text size="xs" c="dimmed" mb="xs">Last heartbeat {formatIst(d.last_seen_at)}. Empty hours mean no heartbeat arrived (device off, asleep or offline).</Text>
        {timeline.data && <HeartbeatTimeline buckets={timeline.data} />}
      </Paper>

      <Grid>
        <Grid.Col span={{ base: 12, md: 6 }}>
          <Paper withBorder p="md" h="100%">
            <Title order={5} mb="xs">Latest heartbeat</Title>
            {hb ? (
              <SimpleGrid cols={2}>
                <Field name="OS" value={`${hb.os_edition} (${hb.os_build})`} />
                <Field name="Agent version" value={hb.agent_version} />
                <Field name="Power" value={`${label(hb.power)}${hb.battery_percent != null ? `, battery ${hb.battery_percent}%` : ''}`} />
                <Field name="Network" value={label(hb.network)} />
                <Field name="Service health" value={label(hb.service_health)} />
                <Field name="Uptime" value={`${Math.floor(hb.uptime_s / 3600)} h`} />
              </SimpleGrid>
            ) : <Text size="sm" c="dimmed">No heartbeat yet.</Text>}
          </Paper>
        </Grid.Col>
        <Grid.Col span={{ base: 12, md: 6 }}>
          <Paper withBorder p="md" h="100%">
            <Title order={5} mb="xs">Identity</Title>
            {d.enrollment ? (
              <SimpleGrid cols={2}>
                <Field name="Key protection" value={d.enrollment.key_protection === 'tpm' ? 'TPM 2.0' : 'Software (DPAPI)'} />
                <Field name="Certificate valid until" value={formatIst(d.enrollment.cert_not_after)} />
                <Field name="Enrolled" value={formatIst(d.enrollment.enrolled_at)} />
                <Field name="Thumbprint" value={<Code>{d.enrollment.cert_thumbprint.slice(0, 16)}…</Code>} />
              </SimpleGrid>
            ) : <Text size="sm" c="dimmed">Not enrolled.</Text>}
          </Paper>
        </Grid.Col>
        <Grid.Col span={12}>
          <Paper withBorder p="md">
            <Title order={5} mb="xs">Inventory {d.inventory_captured_at && <Text span size="xs" c="dimmed">captured {formatIst(d.inventory_captured_at)}</Text>}</Title>
            {inv ? (
              <SimpleGrid cols={{ base: 2, md: 4 }}>
                <Field name="CPU" value={inv.cpu} />
                <Field name="RAM" value={gb(inv.ram_bytes)} />
                <Field name="Disks" value={inv.disks?.map((x) => `${x.model ?? 'disk'} ${gb(x.size_bytes)}`).join(', ')} />
                <Field name="BIOS" value={`${d.hardware_revision?.bios_vendor ?? ''} ${inv.bios_version ?? ''}`} />
                <Field name="TPM" value={inv.tpm?.present ? `Present (${inv.tpm.version ?? 'unknown version'})` : 'Not present'} />
                <Field name="Secure Boot" value={inv.secure_boot && label(inv.secure_boot)} />
                <Field name="BitLocker (read-only)" value={inv.bitlocker_volumes?.map((v) => `${v.mount_point} ${v.protection}`).join(', ')} />
                <Field name="Joined" value={`Domain ${yesNo(inv.domain_joined)} · Entra ${yesNo(inv.entra_joined)}`} />
                <Field name="Other MDM present" value={yesNo(inv.mdm_enrolled)} />
                <Field name="User signed in" value={yesNo(inv.user_logged_on)} />
              </SimpleGrid>
            ) : <Text size="sm" c="dimmed">No inventory yet.</Text>}
          </Paper>
        </Grid.Col>
      </Grid>
    </Stack>
  );
}

/** Today's provisioning queue: generate the single-use token, watch cert + heartbeat checks, record QC sign-off. */
export function QcScreen({ canCreateToken }: { canCreateToken: boolean }) {
  const qc = useQueryClient();
  const queue = useQuery({ queryKey: ['qc-queue'], refetchInterval: 15_000, queryFn: async () => (await api.GET('/v1/qc/queue')).data! });
  const devices = useQuery({
    queryKey: ['devices', 'in_stock'],
    queryFn: async () => (await api.GET('/v1/devices', { params: { query: { lifecycle_state: 'in_stock', limit: 200 } } })).data!,
  });
  const [token, setToken] = useState<Schemas['EnrollmentTokenDto'] | null>(null);
  const [signing, setSigning] = useState<Schemas['QcQueueItemDto'] | null>(null);
  const createToken = useMutation({
    mutationFn: async (id: string) => (await api.POST('/v1/devices/{id}/enrollment-tokens', { params: { path: { id } } })).data!,
    onSuccess: (t) => { setToken(t); void qc.invalidateQueries({ queryKey: ['qc-queue'] }); void qc.invalidateQueries({ queryKey: ['devices'] }); },
  });
  const ok = (v: boolean) => <Badge color={v ? 'green' : 'gray'} variant="light">{v ? 'OK' : 'Waiting'}</Badge>;
  const sendNotice = useMutation({
    mutationFn: async (id: string) => (await api.POST('/v1/devices/{id}/qc/test-notice', { params: { path: { id } } })).data!,
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['qc-queue'] }),
  });
  const NOTICE: Record<string, { color: string; text: string }> = {
    ok: { color: 'green', text: 'OK (signed ack)' }, pending: { color: 'blue', text: 'Sent, waiting' },
    failed: { color: 'red', text: 'Failed — send again' }, not_sent: { color: 'gray', text: 'Not sent' },
  };

  return (
    <Stack>
      <Title order={3}>Enrollment and QC</Title>
      {canCreateToken && (
        <Paper withBorder p="md">
          <Title order={5} mb="xs">Start provisioning</Title>
          <Group align="flex-end">
            <Select searchable placeholder="Registered device (in stock)" w={360} data={devices.data?.items.map((d) => ({ value: d.id, label: `${d.rentfoxxy_asset_id} · ${d.serial_number}` })) ?? []}
              onChange={(id) => id && createToken.mutate(id)} disabled={createToken.isPending} label="Generate an enrollment token for" />
          </Group>
          {createToken.error && <ErrorBox error={createToken.error} />}
          {token && (
            <Alert mt="md" color="blue" title="Enrollment token (shown once, valid 24 h, single use)">
              <Code block>{`msiexec /i rdc-agent.msi AGENT_ENDPOINT=<agent URL> ENROLL_TOKEN=${token.token} /qn`}</Code>
              <Group mt="xs">
                <CopyButton value={token.token}>{({ copied, copy }) => <Button size="xs" onClick={copy}>{copied ? 'Copied' : 'Copy token'}</Button>}</CopyButton>
                <Text size="xs">Expires {formatIst(token.expires_at)}. Generating a new token invalidates this one.</Text>
              </Group>
            </Alert>
          )}
        </Paper>
      )}
      {queue.error && <ErrorBox error={queue.error} />}
      {sendNotice.error && <ErrorBox error={sendNotice.error} />}
      <Text size="sm" c="dimmed">The test notice shows a fixed RentFoxxy message on the laptop; close it there. QC needs certificate, heartbeat and test notice OK.</Text>
      <Table striped>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Asset ID</Table.Th><Table.Th>Serial</Table.Th><Table.Th>Certificate</Table.Th><Table.Th>Heartbeat</Table.Th>
            <Table.Th>Test notice</Table.Th><Table.Th>Key</Table.Th><Table.Th>Status</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {queue.data?.map((d) => (
            <Table.Tr key={d.device_id}>
              <Table.Td>{d.rentfoxxy_asset_id}</Table.Td>
              <Table.Td>{d.serial_number}</Table.Td>
              <Table.Td>{ok(d.certificate_ok)}</Table.Td>
              <Table.Td>{ok(d.heartbeat_ok)}</Table.Td>
              <Table.Td>
                <Group gap={4}>
                  <Badge color={NOTICE[d.test_notice]?.color ?? 'gray'} variant="light">{NOTICE[d.test_notice]?.text ?? d.test_notice}</Badge>
                  {!d.qc_passed_at && d.certificate_ok && d.heartbeat_ok && d.test_notice !== 'ok' && d.test_notice !== 'pending' && (
                    <Button size="compact-xs" variant="light" onClick={() => sendNotice.mutate(d.device_id)} loading={sendNotice.isPending}>Send test notice</Button>
                  )}
                </Group>
              </Table.Td>
              <Table.Td>{d.key_protection === 'tpm' ? 'TPM' : d.key_protection ? 'Software' : '—'}</Table.Td>
              <Table.Td>
                {d.qc_passed_at ? <Badge color="green">QC passed {formatIst(d.qc_passed_at)}</Badge>
                  : <Button size="xs" disabled={!d.certificate_ok || !d.heartbeat_ok || d.test_notice !== 'ok'} onClick={() => setSigning(d)}>Sign off QC</Button>}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {signing && <QcSignOff item={signing} onClose={() => setSigning(null)} />}
    </Stack>
  );
}

function QcSignOff({ item, onClose }: { item: Schemas['QcQueueItemDto']; onClose: () => void }) {
  const qc = useQueryClient();
  const [notes, setNotes] = useState('');
  const signOff = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/qc-signoff', { params: { path: { id: item.device_id } }, body: { notes } })).data!,
    onSuccess: () => { void qc.invalidateQueries({ queryKey: ['qc-queue'] }); onClose(); },
  });
  return (
    <Modal opened onClose={onClose} title={`QC sign-off: ${item.rentfoxxy_asset_id}`}>
      <Stack>
        <Text size="sm">Certificate OK and first heartbeat received. Record what you checked physically.</Text>
        <Textarea label="QC notes (at least 10 characters)" minRows={3} value={notes} onChange={(e) => setNotes(e.currentTarget.value)} />
        {signOff.error && <ErrorBox error={signOff.error} />}
        <Button disabled={notes.trim().length < 10} loading={signOff.isPending} onClick={() => signOff.mutate()}>Record sign-off</Button>
      </Stack>
    </Modal>
  );
}
