import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Anchor, Badge, Button, Code, FileInput, Group, List, Modal, Paper, Select, SimpleGrid, Stack, Table, Text, TextInput, Textarea, ThemeIcon, Title,
} from '@mantine/core';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { formatIst } from './time';

const label = (s: string) => s.replace(/_/g, ' ');
const SEVERITY_COLOR: Record<string, string> = { critical: 'red', high: 'orange', medium: 'yellow', low: 'gray' };

/** A severity is shown as text + colour, never colour alone. */
export function SeverityBadge({ severity }: { severity: string }) {
  return <Badge color={SEVERITY_COLOR[severity] ?? 'gray'} variant="light">{severity}</Badge>;
}

/** Ask for a note (and optionally require one), then run the action. */
function NoteModal({ title, required, onSubmit, onClose, pending, error }: {
  title: string; required: boolean; onSubmit: (note: string) => void; onClose: () => void; pending: boolean; error: unknown;
}) {
  const [note, setNote] = useState('');
  return (
    <Modal opened onClose={onClose} title={title}>
      <Stack>
        <Textarea label={required ? 'What did you find or do? (at least 10 characters)' : 'Note (optional)'} value={note}
          onChange={(e) => setNote(e.currentTarget.value)} autosize minRows={3} />
        {error ? <ErrorBox error={error} /> : null}
        <Button onClick={() => onSubmit(note)} loading={pending} disabled={required && note.trim().length < 10}>{title}</Button>
      </Stack>
    </Modal>
  );
}

/** Security alerts: tamper, posture, component changes, updates, mass actions. Alerts never queue commands. */
export function Alerts({ perms, onOpenDevice }: { perms: Set<string>; onOpenDevice: (id: string) => void }) {
  const qc = useQueryClient();
  const [status, setStatus] = useState<string | null>('open');
  const [severity, setSeverity] = useState<string | null>(null);
  const [acting, setActing] = useState<{ id: string; to: 'acknowledge' | 'resolve' } | null>(null);
  const alerts = useQuery({
    queryKey: ['alerts', status, severity],
    queryFn: async () => (await api.GET('/v1/security-events', { params: { query: { status: status ?? undefined, severity: severity ?? undefined, limit: 100 } } })).data!,
  });
  const act = useMutation({
    mutationFn: async ({ id, to, note }: { id: string; to: 'acknowledge' | 'resolve'; note: string }) =>
      to === 'acknowledge'
        ? (await api.POST('/v1/security-events/{id}/acknowledge', { params: { path: { id } }, body: { note: note || null } })).data
        : (await api.POST('/v1/security-events/{id}/resolve', { params: { path: { id } }, body: { note } })).data,
    onSuccess: () => { setActing(null); void qc.invalidateQueries({ queryKey: ['alerts'] }); },
  });
  const manage = perms.has('security_event_manage');
  return (
    <Stack>
      <Title order={3}>Alerts</Title>
      <Text size="sm" c="dimmed">Raised by agents (signed) and by the backend. An alert is a prompt for a person; it never sends a command to a device.</Text>
      <Group>
        <Select label="Status" data={['open', 'acknowledged', 'resolved']} value={status} onChange={setStatus} clearable placeholder="Any" />
        <Select label="Severity at least" data={['critical', 'high', 'medium', 'low']} value={severity} onChange={setSeverity} clearable placeholder="Any" />
      </Group>
      {alerts.error && <ErrorBox error={alerts.error} />}
      <Table striped>
        <Table.Thead>
          <Table.Tr><Table.Th>When (IST)</Table.Th><Table.Th>Severity</Table.Th><Table.Th>Alert</Table.Th><Table.Th>Device</Table.Th><Table.Th>Status</Table.Th><Table.Th /></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {alerts.data?.items.map((a) => (
            <Table.Tr key={a.id}>
              <Table.Td>{formatIst(a.created_at)}</Table.Td>
              <Table.Td><SeverityBadge severity={a.severity} /></Table.Td>
              <Table.Td>
                <Text size="sm">{label(a.type)}</Text>
                <Text size="xs" c="dimmed">{a.source}{a.signature_valid === false && ' · signature invalid'}</Text>
              </Table.Td>
              <Table.Td>{a.device_id ? <Anchor component="button" size="sm" onClick={() => onOpenDevice(a.device_id!)}>{a.device_id.slice(0, 8)}…</Anchor> : '—'}</Table.Td>
              <Table.Td>
                <Text size="sm">{a.status}</Text>
                {a.resolution_note && <Text size="xs" c="dimmed">{a.resolution_note}</Text>}
              </Table.Td>
              <Table.Td>
                {manage && a.status !== 'resolved' && (
                  <Group gap="xs">
                    {a.status === 'open' && <Button size="xs" variant="default" onClick={() => setActing({ id: a.id, to: 'acknowledge' })}>Acknowledge</Button>}
                    <Button size="xs" variant="default" onClick={() => setActing({ id: a.id, to: 'resolve' })}>Resolve</Button>
                  </Group>
                )}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {alerts.data?.items.length === 0 && <Text c="dimmed">No alerts match.</Text>}
      {acting && (
        <NoteModal title={acting.to === 'resolve' ? 'Resolve alert' : 'Acknowledge alert'} required={acting.to === 'resolve'} pending={act.isPending}
          error={act.error} onClose={() => setActing(null)} onSubmit={(note) => act.mutate({ ...acting, note })} />
      )}
    </Stack>
  );
}

type Posture = { defender_realtime?: string; firewall?: string; local_admin_signed_in?: boolean | null; safe_mode?: boolean; last_update_installed_at?: string | null };
type Inventory = { secure_boot?: string; tpm?: { present?: boolean }; bitlocker_volumes?: { mount_point: string; protection: string }[] };

function Check({ ok, text }: { ok: boolean | null; text: string }) {
  const [color, mark] = ok === null ? ['gray', '?'] : ok ? ['green', '✓'] : ['red', '✕'];
  return (
    <List.Item icon={<ThemeIcon color={color} size={20} radius="xl" aria-label={ok === null ? 'unknown' : ok ? 'ok' : 'problem'}>{mark}</ThemeIcon>}>
      <Text size="sm">{text}</Text>
    </List.Item>
  );
}

/** Device page: protection checklist, hardware baseline vs reported parts, lifecycle and update ring. */
export function DeviceProtection({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const id = device.id;
  const comps = useQuery({ queryKey: ['device', id, 'components'], queryFn: async () => (await api.GET('/v1/devices/{id}/components', { params: { path: { id } } })).data! });
  const inv = (device.latest_inventory ?? null) as Inventory | null;
  const posture = (comps.data?.posture ?? null) as Posture | null;
  const vols = inv?.bitlocker_volumes ?? [];
  return (
    <SimpleGrid cols={{ base: 1, md: 2 }}>
      <Paper withBorder p="md">
        <Title order={5} mb="xs">Protection checklist (read-only)</Title>
        <Text size="xs" c="dimmed" mb="xs">Reported by the agent. Devisafe Everywhere never turns these off; a regression raises an alert.</Text>
        <List spacing={6}>
          <Check ok={vols.length ? vols.every((v) => v.protection === 'on') : null} text={`BitLocker: ${vols.map((v) => `${v.mount_point} ${v.protection}`).join(', ') || 'unknown'}`} />
          <Check ok={inv?.secure_boot ? inv.secure_boot === 'enabled' : null} text={`Secure Boot: ${inv?.secure_boot ?? 'unknown'}`} />
          <Check ok={inv?.tpm ? !!inv.tpm.present : null} text={`TPM: ${inv?.tpm ? (inv.tpm.present ? 'present' : 'not present') : 'unknown'}`} />
          <Check ok={posture?.defender_realtime ? posture.defender_realtime === 'on' : null} text={`Defender real-time protection: ${posture?.defender_realtime ?? 'unknown'}`} />
          <Check ok={posture?.firewall ? posture.firewall === 'on' : null} text={`Firewall (all profiles): ${posture?.firewall ?? 'unknown'}`} />
          <Check ok={posture?.local_admin_signed_in == null ? null : !posture.local_admin_signed_in} text={`Signed-in user is a local admin: ${posture?.local_admin_signed_in == null ? 'unknown' : posture.local_admin_signed_in ? 'yes' : 'no'}`} />
          <Check ok={posture ? !posture.safe_mode : null} text={`Safe Mode: ${posture ? (posture.safe_mode ? 'yes' : 'no') : 'unknown'}`} />
        </List>
        {posture?.last_update_installed_at && <Text size="xs" c="dimmed" mt="xs">Last Windows update installed {formatIst(posture.last_update_installed_at)}</Text>}
      </Paper>
      <Components id={id} data={comps.data} error={comps.error} canAccept={perms.has('lifecycle_manage')} />
      <Lifecycle device={device} perms={perms} />
      {perms.has('lifecycle_manage') && <UpdateSettings id={id} />}
    </SimpleGrid>
  );
}

function Components({ id, data, error, canAccept }: { id: string; data?: Schemas['DeviceComponentsDto']; error: unknown; canAccept: boolean }) {
  const qc = useQueryClient();
  const [accepting, setAccepting] = useState(false);
  const accept = useMutation({
    mutationFn: async (reason: string) => (await api.POST('/v1/devices/{id}/components/baseline', { params: { path: { id } }, body: { reason } })).data,
    onSuccess: () => { setAccepting(false); void qc.invalidateQueries({ queryKey: ['device', id] }); },
  });
  return (
    <Paper withBorder p="md">
      <Group justify="space-between" mb="xs">
        <Title order={5}>Hardware baseline</Title>
        {canAccept && (data?.changes.length ?? 0) > 0 && <Button size="xs" variant="default" onClick={() => setAccepting(true)}>Accept current parts</Button>}
      </Group>
      {error ? <ErrorBox error={error} /> : null}
      {data && !data.baseline && <Text size="sm" c="dimmed">No baseline yet: it is taken from the first inventory that lists parts (agent 2.x).</Text>}
      {data?.baseline && (
        <Text size="xs" c="dimmed" mb="xs">
          {data.baseline.source === 'accepted' ? `Accepted ${formatIst(data.baseline.set_at)}: ${data.baseline.reason}` : `From the first inventory, ${formatIst(data.baseline.set_at)}`}
        </Text>
      )}
      {data && data.changes.length === 0 && data.baseline && <Text size="sm">Reported parts match the baseline.</Text>}
      {data && data.changes.length > 0 && (
        <Alert color="orange" title={`${data.changes.length} part change(s) since the baseline`}>
          <List size="sm">
            {data.changes.map((c, i) => <List.Item key={i}><b>{c.change}</b> {c.class}: <Code>{c.component}</Code></List.Item>)}
          </List>
        </Alert>
      )}
      {accepting && (
        <NoteModal title="Accept current parts as the baseline" required pending={accept.isPending} error={accept.error}
          onClose={() => setAccepting(false)} onSubmit={(r) => accept.mutate(r)} />
      )}
    </Paper>
  );
}

const METHODS = [
  { value: 'devicesure_certified_wipe', label: 'DeviceSure certified wipe' },
  { value: 'nist_purge', label: 'NIST 800-88 purge' },
  { value: 'nist_clear', label: 'NIST 800-88 clear' },
  { value: 'crypto_erase', label: 'Cryptographic erase' },
  { value: 'physical_destruction', label: 'Physical destruction' },
];

function Lifecycle({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const qc = useQueryClient();
  const id = device.id;
  const [action, setAction] = useState<'return' | 'reimage' | null>(null);
  const [decom, setDecom] = useState<{ reason: string; method: string | null; evidence: string } | null>(null);
  const [verify, setVerify] = useState<boolean | null>(null);
  const record = useQuery({
    queryKey: ['device', id, 'decommission'], retry: false,
    queryFn: async () => (await api.GET('/v1/devices/{id}/decommission', { params: { path: { id } } })).data ?? null,
  });
  const refresh = () => void qc.invalidateQueries({ queryKey: ['device', id] });
  const move = useMutation({
    mutationFn: async ({ to, reason }: { to: 'return' | 'reimage'; reason: string }) =>
      to === 'return'
        ? (await api.POST('/v1/devices/{id}/return', { params: { path: { id } }, body: { reason } })).data
        : (await api.POST('/v1/devices/{id}/reimage', { params: { path: { id } }, body: { reason } })).data,
    onSuccess: () => { setAction(null); refresh(); },
  });
  const request = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/decommission', {
      params: { path: { id } }, body: { reason: decom!.reason, sanitisation_method: decom!.method!, sanitisation_evidence_ref: decom!.evidence || null },
    })).data,
    onSuccess: () => { setDecom(null); refresh(); },
  });
  const decide = useMutation({
    mutationFn: async ({ approve, note }: { approve: boolean; note: string }) =>
      (await api.POST('/v1/devices/{id}/decommission/verify', { params: { path: { id } }, body: { approve, note } })).data,
    onSuccess: () => { setVerify(null); refresh(); },
  });
  const s = device.lifecycle_state;
  const r = record.data;
  const manage = perms.has('lifecycle_manage');
  return (
    <Paper withBorder p="md">
      <Title order={5} mb="xs">Lifecycle</Title>
      <Text size="sm" mb="xs">State: <b>{label(s)}</b></Text>
      <Group gap="xs">
        {manage && s === 'dispatched' && <Button size="xs" variant="default" onClick={() => setAction('return')}>Record return</Button>}
        {manage && ['returned', 'in_stock', 'provisioning', 'qc_passed'].includes(s) && <Button size="xs" variant="default" onClick={() => setAction('reimage')}>Start reimage</Button>}
        {perms.has('decommission_request') && s !== 'dispatched' && s !== 'decommissioned' && r?.status !== 'pending' && (
          <Button size="xs" color="red" variant="light" onClick={() => setDecom({ reason: '', method: null, evidence: '' })}>Request decommission</Button>
        )}
      </Group>
      {s === 'reimaging' && <Text size="xs" c="dimmed" mt="xs">The old certificate is revoked. Generate a new enrollment token to re-enroll after the reimage.</Text>}
      {r && (
        <Alert mt="sm" color={r.status === 'completed' ? 'gray' : r.status === 'pending' ? 'yellow' : 'blue'} title={`Decommission ${r.status}`}>
          <Text size="sm">{METHODS.find((m) => m.value === r.sanitisation_method)?.label ?? r.sanitisation_method}{r.sanitisation_evidence_ref && ` · evidence ${r.sanitisation_evidence_ref}`}</Text>
          <Text size="sm">Requested {formatIst(r.requested_at)}: {r.reason}</Text>
          {r.verifier_note && <Text size="sm">Verifier: {r.verifier_note}</Text>}
          {r.status === 'pending' && perms.has('decommission_verify') && (
            <Group mt="xs" gap="xs">
              <Button size="xs" color="red" onClick={() => setVerify(true)}>Verify and decommission</Button>
              <Button size="xs" variant="default" onClick={() => setVerify(false)}>Send back</Button>
            </Group>
          )}
          {r.status === 'pending' && <Text size="xs" c="dimmed" mt={4}>A different person from the requester must verify.</Text>}
        </Alert>
      )}
      {action && (
        <NoteModal title={action === 'return' ? 'Record return' : 'Start reimage (revokes the certificate)'} required pending={move.isPending}
          error={move.error} onClose={() => setAction(null)} onSubmit={(reason) => move.mutate({ to: action, reason })} />
      )}
      {verify !== null && (
        <NoteModal title={verify ? 'Verify and decommission' : 'Send back to requester'} required pending={decide.isPending} error={decide.error}
          onClose={() => setVerify(null)} onSubmit={(note) => decide.mutate({ approve: verify, note })} />
      )}
      {decom && (
        <Modal opened onClose={() => setDecom(null)} title="Request decommission">
          <Stack>
            <Select label="Sanitisation method" data={METHODS} value={decom.method} onChange={(v) => setDecom({ ...decom, method: v })} required />
            <TextInput label="Evidence reference (wipe report id)" value={decom.evidence} onChange={(e) => setDecom({ ...decom, evidence: e.currentTarget.value })} />
            <Textarea label="Reason (at least 10 characters)" value={decom.reason} onChange={(e) => setDecom({ ...decom, reason: e.currentTarget.value })} />
            {request.error && <ErrorBox error={request.error} />}
            <Button color="red" onClick={() => request.mutate()} loading={request.isPending} disabled={!decom.method || decom.reason.trim().length < 10}>Request</Button>
          </Stack>
        </Modal>
      )}
    </Paper>
  );
}

function UpdateSettings({ id }: { id: string }) {
  const [ring, setRing] = useState<string | null>(null);
  const [pin, setPin] = useState('');
  const save = useMutation({
    mutationFn: async () => (await api.PUT('/v1/devices/{id}/update-settings', { params: { path: { id } }, body: { ring: ring!, pinned_version: pin.trim() || null } })).data!,
  });
  return (
    <Paper withBorder p="md">
      <Title order={5} mb="xs">Agent updates</Title>
      <Text size="xs" c="dimmed" mb="xs">Canary devices get new agent builds first, then pilot, then broad. A pinned version is installed and kept.</Text>
      <Group align="flex-end">
        <Select label="Ring" data={['canary', 'pilot', 'broad']} value={ring ?? save.data?.ring ?? null} onChange={setRing} placeholder="broad (default)" w={160} />
        <TextInput label="Pinned version" placeholder="none" value={pin} onChange={(e) => setPin(e.currentTarget.value)} w={140} />
        <Button variant="default" onClick={() => save.mutate()} disabled={!ring} loading={save.isPending}>Save</Button>
      </Group>
      {save.error && <ErrorBox error={save.error} />}
      {save.isSuccess && <Text size="xs" c="green.8" mt="xs">Saved: {save.data.ring}{save.data.pinned_version && `, pinned to ${save.data.pinned_version}`}.</Text>}
    </Paper>
  );
}

/** Platform: signed agent releases, ring promotion, pause, kill (with signed rollback) and the fleet kill switch. */
export function AgentReleases() {
  const qc = useQueryClient();
  const releases = useQuery({ queryKey: ['agent-releases'], queryFn: async () => (await api.GET('/v1/platform/agent-releases')).data! });
  const [upload, setUpload] = useState<{ file: File | null; version: string; notes: string } | null>(null);
  const [acting, setActing] = useState<{ id: string | null; action: 'pause' | 'resume' | 'kill' | 'halt' } | null>(null);
  const refresh = () => void qc.invalidateQueries({ queryKey: ['agent-releases'] });
  const send = useMutation({
    mutationFn: async () => (await api.POST('/v1/platform/agent-releases', {
      params: { query: { version: upload!.version.trim(), notes: upload!.notes || undefined } },
      body: upload!.file as unknown as never, bodySerializer: (b: unknown) => b as Blob, headers: { 'Content-Type': 'application/octet-stream' },
    })).data,
    onSuccess: () => { setUpload(null); refresh(); },
  });
  const promote = useMutation({
    mutationFn: async ({ id, ring }: { id: string; ring: string }) => (await api.POST('/v1/platform/agent-releases/{id}/promote', { params: { path: { id } }, body: { ring } })).data,
    onSuccess: refresh,
  });
  const act = useMutation({
    mutationFn: async ({ id, action, reason }: { id: string | null; action: 'pause' | 'resume' | 'kill' | 'halt'; reason: string }) => {
      if (action === 'halt') return (await api.POST('/v1/platform/agent-releases/halt', { body: { reason } })).data;
      const path = { params: { path: { id: id! } }, body: { reason } };
      if (action === 'pause') return (await api.POST('/v1/platform/agent-releases/{id}/pause', path)).data;
      if (action === 'resume') return (await api.POST('/v1/platform/agent-releases/{id}/resume', path)).data;
      return (await api.POST('/v1/platform/agent-releases/{id}/kill', path)).data;
    },
    onSuccess: () => { setActing(null); refresh(); },
  });
  const next: Record<string, string | undefined> = { canary: 'pilot', pilot: 'broad' };
  return (
    <Stack>
      <Group justify="space-between">
        <Title order={3}>Agent releases</Title>
        <Group>
          <Button variant="default" onClick={() => setUpload({ file: null, version: '', notes: '' })}>Upload MSI</Button>
          <Button color="red" variant="light" onClick={() => setActing({ id: null, action: 'halt' })}>Halt all updates</Button>
        </Group>
      </Group>
      <Text size="sm" c="dimmed">Each manifest is signed by the platform update key; agents verify it and the package hash, health-check for 10 minutes and roll back on their own. Three failure reports pause a release.</Text>
      {releases.error && <ErrorBox error={releases.error} />}
      <Table striped>
        <Table.Thead>
          <Table.Tr><Table.Th>Version</Table.Th><Table.Th>Ring</Table.Th><Table.Th>Status</Table.Th><Table.Th>Failures</Table.Th><Table.Th>Uploaded (IST)</Table.Th><Table.Th>SHA-256</Table.Th><Table.Th /></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {releases.data?.map((r) => (
            <Table.Tr key={r.id}>
              <Table.Td>{r.version}{r.notes && <Text size="xs" c="dimmed">{r.notes}</Text>}</Table.Td>
              <Table.Td>{r.ring}</Table.Td>
              <Table.Td><Badge variant="light" color={r.status === 'active' ? 'green' : r.status === 'paused' ? 'yellow' : 'red'}>{r.status}</Badge>{r.has_rollback && <Text size="xs">rollback signed</Text>}</Table.Td>
              <Table.Td>{r.failure_count}</Table.Td>
              <Table.Td>{formatIst(r.created_at)}</Table.Td>
              <Table.Td><Code>{r.sha256.slice(0, 12)}…</Code></Table.Td>
              <Table.Td>
                <Group gap="xs">
                  {r.status === 'active' && next[r.ring] && <Button size="xs" variant="default" loading={promote.isPending} onClick={() => promote.mutate({ id: r.id, ring: next[r.ring]! })}>Promote to {next[r.ring]}</Button>}
                  {r.status === 'active' && <Button size="xs" variant="default" onClick={() => setActing({ id: r.id, action: 'pause' })}>Pause</Button>}
                  {r.status === 'paused' && <Button size="xs" variant="default" onClick={() => setActing({ id: r.id, action: 'resume' })}>Resume</Button>}
                  {r.status !== 'killed' && <Button size="xs" color="red" variant="light" onClick={() => setActing({ id: r.id, action: 'kill' })}>Kill</Button>}
                </Group>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {promote.error && <ErrorBox error={promote.error} />}
      {upload && (
        <Modal opened onClose={() => setUpload(null)} title="Upload agent MSI">
          <Stack>
            <FileInput label="MSI (signed in CI)" accept=".msi" value={upload.file} onChange={(f) => setUpload({ ...upload, file: f })} />
            <TextInput label="Version" placeholder="1.4.0" value={upload.version} onChange={(e) => setUpload({ ...upload, version: e.currentTarget.value })} />
            <TextInput label="Notes" value={upload.notes} onChange={(e) => setUpload({ ...upload, notes: e.currentTarget.value })} />
            <Text size="xs" c="dimmed">Starts in the canary ring.</Text>
            {send.error && <ErrorBox error={send.error} />}
            <Button onClick={() => send.mutate()} loading={send.isPending} disabled={!upload.file || !upload.version.trim()}>Upload and sign</Button>
          </Stack>
        </Modal>
      )}
      {acting && (
        <NoteModal title={{ halt: 'Halt all updates (pauses every active release)', pause: 'Pause release', resume: 'Resume release', kill: 'Kill release (devices on it roll back)' }[acting.action]}
          required pending={act.isPending} error={act.error} onClose={() => setActing(null)} onSubmit={(reason) => act.mutate({ ...acting, reason })} />
      )}
    </Stack>
  );
}
