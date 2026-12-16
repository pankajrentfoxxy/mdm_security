import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Anchor, Badge, Button, Code, FileInput, Group, List, Modal, Paper, Select, Stack, Table, Text, TextInput, Textarea, ThemeIcon, Title,
} from '@mantine/core';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { formatIst } from './time';
import { IconCircleCheck, IconCircleX, IconHelpCircle } from '@tabler/icons-react';
import { EmptyState, PageHeader, Section } from './ui';
import { ALERT_TEXT, alertTitle } from './alertText';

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
    <>
      <PageHeader title="Alerts" description="Warnings from devices and from the system. An alert asks a person to look; it never does anything to a device by itself." />
      <Stack>
        <Group>
          <Select label="Status" data={[{ value: 'open', label: 'Open' }, { value: 'acknowledged', label: 'Being looked at' }, { value: 'resolved', label: 'Resolved' }]}
            value={status} onChange={setStatus} clearable placeholder="Any" w={200} />
          <Select label="Severity" data={[{ value: 'critical', label: 'Critical only' }, { value: 'high', label: 'High and above' }, { value: 'medium', label: 'Medium and above' }, { value: 'low', label: 'All' }]}
            value={severity} onChange={setSeverity} clearable placeholder="Any" w={200} />
        </Group>
        {alerts.error && <ErrorBox error={alerts.error} />}
        <Paper p={0} style={{ overflow: 'hidden' }}>
          {alerts.data?.items.length === 0 ? (
            <EmptyState icon={IconCircleCheck} title="No alerts match">Try a different status or severity.</EmptyState>
          ) : (
            <Table.ScrollContainer minWidth={860}>
              <Table highlightOnHover>
                <Table.Thead>
                  <Table.Tr><Table.Th w={100}>Severity</Table.Th><Table.Th>What happened</Table.Th><Table.Th>Device</Table.Th><Table.Th>When (IST)</Table.Th><Table.Th>Status</Table.Th><Table.Th /></Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {alerts.data?.items.map((a) => (
                    <Table.Tr key={a.id}>
                      <Table.Td><SeverityBadge severity={a.severity} /></Table.Td>
                      <Table.Td maw={420}>
                        <Text size="sm" fw={600}>{alertTitle(a.type)}</Text>
                        {ALERT_TEXT[a.type] && <Text size="xs" c="dimmed">{ALERT_TEXT[a.type]!.next}</Text>}
                        {a.signature_valid === false && <Text size="xs" c="red">Signature invalid</Text>}
                      </Table.Td>
                      <Table.Td>{a.device_id ? <Anchor component="button" size="sm" fw={600} style={{ whiteSpace: 'nowrap' }} onClick={() => onOpenDevice(a.device_id!)}>{a.device_asset_id ?? a.device_id.slice(0, 8)}</Anchor> : <Text size="sm" c="dimmed">Platform</Text>}</Table.Td>
                      <Table.Td style={{ whiteSpace: 'nowrap' }}><Text size="sm">{formatIst(a.created_at)}</Text></Table.Td>
                      <Table.Td>
                        <Badge style={{ overflow: 'visible' }} styles={{ label: { overflow: 'visible' } }} color={a.status === 'open' ? 'orange' : a.status === 'acknowledged' ? 'blue' : 'green'}>{a.status === 'acknowledged' ? 'being looked at' : a.status}</Badge>
                        {a.resolution_note && <Text size="xs" c="dimmed" lineClamp={2}>{a.resolution_note}</Text>}
                      </Table.Td>
                      <Table.Td>
                        {manage && a.status !== 'resolved' && (
                          <Group gap="xs" wrap="nowrap">
                            {a.status === 'open' && <Button size="xs" variant="default" onClick={() => setActing({ id: a.id, to: 'acknowledge' })}>I'm on it</Button>}
                            <Button size="xs" variant="light" onClick={() => setActing({ id: a.id, to: 'resolve' })}>Resolve</Button>
                          </Group>
                        )}
                      </Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          )}
        </Paper>
        {acting && (
          <NoteModal title={acting.to === 'resolve' ? 'Resolve alert' : 'Mark as being looked at'} required={acting.to === 'resolve'} pending={act.isPending}
            error={act.error} onClose={() => setActing(null)} onSubmit={(note) => act.mutate({ ...acting, note })} />
        )}
      </Stack>
    </>
  );
}

type Posture = { defender_realtime?: string; firewall?: string; local_admin_signed_in?: boolean | null; safe_mode?: boolean; last_update_installed_at?: string | null };
type Inventory = { secure_boot?: string; tpm?: { present?: boolean }; bitlocker_volumes?: { mount_point: string; protection: string }[] };

function Check({ ok, text, why }: { ok: boolean | null; text: string; why?: string }) {
  const [color, Icon, word] = ok === null ? ['gray', IconHelpCircle, 'Unknown'] : ok ? ['green', IconCircleCheck, 'OK'] : ['red', IconCircleX, 'Problem'];
  return (
    <List.Item icon={<ThemeIcon color={color} variant="light" size={26} radius="xl" aria-label={word}><Icon size={17} /></ThemeIcon>}>
      <Text size="sm" fw={500}>{text}</Text>
      {why && <Text size="xs" c="dimmed">{why}</Text>}
    </List.Item>
  );
}

/** Protection checklist (read-only): what the agent reports. Devisafe never turns these off. */
export function ProtectionChecklist({ device }: { device: Schemas['DeviceDetailDto'] }) {
  const id = device.id;
  const comps = useQuery({ queryKey: ['device', id, 'components'], queryFn: async () => (await api.GET('/v1/devices/{id}/components', { params: { path: { id } } })).data! });
  const inv = (device.latest_inventory ?? null) as Inventory | null;
  const posture = (comps.data?.posture ?? null) as Posture | null;
  const vols = inv?.bitlocker_volumes ?? [];
  return (
    <Section title="Protection checklist" description="Reported by the device. Devisafe Everywhere never turns these off; if one gets worse, an alert is raised.">
      <List spacing="sm">
        <Check ok={vols.length ? vols.every((v) => v.protection === 'on') : null} text={`Disk encryption (BitLocker): ${vols.map((v) => `${v.mount_point} ${v.protection}`).join(', ') || 'unknown'}`} why="Keeps data safe if the laptop is lost or stolen." />
        <Check ok={inv?.secure_boot ? inv.secure_boot === 'enabled' : null} text={`Secure Boot: ${inv?.secure_boot ?? 'unknown'}`} why="Stops tampered start-up software." />
        <Check ok={inv?.tpm ? !!inv.tpm.present : null} text={`Security chip (TPM): ${inv?.tpm ? (inv.tpm.present ? 'present' : 'not present') : 'unknown'}`} why="Protects the device's identity key." />
        <Check ok={posture?.defender_realtime ? posture.defender_realtime === 'on' : null} text={`Antivirus (Defender real-time): ${posture?.defender_realtime ?? 'unknown'}`} />
        <Check ok={posture?.firewall ? posture.firewall === 'on' : null} text={`Firewall (all profiles): ${posture?.firewall ?? 'unknown'}`} />
        <Check ok={posture?.local_admin_signed_in == null ? null : !posture.local_admin_signed_in} text={`Signed-in user is an administrator: ${posture?.local_admin_signed_in == null ? 'unknown' : posture.local_admin_signed_in ? 'yes' : 'no'}`} why="Administrators can remove software and change security settings." />
        <Check ok={posture ? !posture.safe_mode : null} text={`Running in Safe Mode: ${posture ? (posture.safe_mode ? 'yes' : 'no') : 'unknown'}`} />
      </List>
      {posture?.last_update_installed_at && <Text size="xs" c="dimmed" mt="sm">Last Windows update installed {formatIst(posture.last_update_installed_at)}</Text>}
    </Section>
  );
}

/** Hardware parts reported now versus the baseline taken at handover. */
export function HardwareBaseline({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const id = device.id;
  const comps = useQuery({ queryKey: ['device', id, 'components'], queryFn: async () => (await api.GET('/v1/devices/{id}/components', { params: { path: { id } } })).data! });
  return <Components id={id} data={comps.data} error={comps.error} canAccept={perms.has('lifecycle_manage')} />;
}

export { Lifecycle, UpdateSettings };

function Components({ id, data, error, canAccept }: { id: string; data?: Schemas['DeviceComponentsDto']; error: unknown; canAccept: boolean }) {
  const qc = useQueryClient();
  const [accepting, setAccepting] = useState(false);
  const accept = useMutation({
    mutationFn: async (reason: string) => (await api.POST('/v1/devices/{id}/components/baseline', { params: { path: { id } }, body: { reason } })).data,
    onSuccess: () => { setAccepting(false); void qc.invalidateQueries({ queryKey: ['device', id] }); },
  });
  return (
    <Paper p="lg">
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

/** Hand a ready laptop to a customer. The customer's flags decide whether notices, lock and wipe are possible afterwards. */
function Assign({ device, onClose, onDone }: { device: Schemas['DeviceDetailDto']; onClose: () => void; onDone: () => void }) {
  const [customer, setCustomer] = useState<string | null>(null);
  const [contract, setContract] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const customers = useQuery({ queryKey: ['customers'], queryFn: async () => (await api.GET('/v1/customers')).data! });
  const contracts = useQuery({
    queryKey: ['customers', customer, 'contracts'], enabled: !!customer,
    queryFn: async () => (await api.GET('/v1/customers/{id}/contracts', { params: { path: { id: customer! } } })).data!,
  });
  const active = contracts.data?.filter((k) => k.status === 'active') ?? [];
  const c = customers.data?.find((x) => x.id === customer);
  const save = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/assignments', { params: { path: { id: device.id } }, body: { contract_id: contract!, reason: reason.trim() } })).data!,
    onSuccess: onDone,
  });
  const error = customers.error ?? contracts.error ?? save.error;
  return (
    <Modal opened onClose={onClose} title={`Assign to a customer: ${device.rentfoxxy_asset_id}`}>
      <Stack>
        <Select label="Customer" searchable required value={customer} onChange={(v) => { setCustomer(v); setContract(null); }} data={customers.data?.map((x) => ({ value: x.id, label: x.name })) ?? []} />
        <Select label="Active contract" required value={contract} onChange={setContract} disabled={!customer} data={active.map((k) => ({ value: k.id, label: k.erp_contract_id }))}
          error={contracts.data && active.length === 0 ? 'This customer has no active contract.' : undefined} />
        {c && !(c.management_disclosed && c.lock_allowed) && (
          <Alert color="yellow" title="Some actions will be refused for this customer">
            {!c.management_disclosed && <Text size="sm">Management is not marked as disclosed: no Lost mode, and no wipe while it is assigned.</Text>}
            {!c.lock_allowed && <Text size="sm">Lock is not allowed for this customer, unless the contract says otherwise.</Text>}
            <Text size="sm">A Security Approver can change this under Customer flags.</Text>
          </Alert>
        )}
        <Textarea label="Reason (at least 10 characters)" required value={reason} onChange={(e) => setReason(e.currentTarget.value)} />
        {error && <ErrorBox error={error} />}
        <Button onClick={() => save.mutate()} loading={save.isPending} disabled={!contract || reason.trim().length < 10}>Assign</Button>
      </Stack>
    </Modal>
  );
}

function Lifecycle({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const qc = useQueryClient();
  const id = device.id;
  const [action, setAction] = useState<'return' | 'reimage' | null>(null);
  const [decom, setDecom] = useState<{ reason: string; method: string | null; evidence: string } | null>(null);
  const [verify, setVerify] = useState<boolean | null>(null);
  const [assigning, setAssigning] = useState(false);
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
    <Paper p="lg">
      <Title order={5} mb="xs">Lifecycle</Title>
      <Text size="sm" mb="xs">State: <b>{label(s)}</b></Text>
      <Group gap="xs">
        {manage && s === 'qc_passed' && <Button size="xs" onClick={() => setAssigning(true)}>Assign to a customer…</Button>}
        {manage && s === 'dispatched' && <Button size="xs" variant="default" onClick={() => setAction('return')}>Record return</Button>}
        {manage && ['returned', 'in_stock', 'provisioning', 'qc_passed'].includes(s) && <Button size="xs" variant="default" onClick={() => setAction('reimage')}>Start reimage</Button>}
        {perms.has('decommission_request') && s !== 'dispatched' && s !== 'decommissioned' && r?.status !== 'pending' && (
          <Button size="xs" color="red" variant="light" onClick={() => setDecom({ reason: '', method: null, evidence: '' })}>Request decommission</Button>
        )}
      </Group>
      {manage && ['in_stock', 'provisioning'].includes(s) && <Text size="xs" c="dimmed" mt="xs">To assign it to a customer, first finish it under Set up new devices (QC sign-off).</Text>}
      {assigning && <Assign device={device} onClose={() => setAssigning(false)} onDone={() => { setAssigning(false); refresh(); }} />}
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
    <Paper p="lg">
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
        <PageHeader title="Agent releases" description="New versions of the device agent, rolled out in rings (canary, pilot, everyone). A release pauses itself if installs fail." />
        <Group>
          <Button variant="default" onClick={() => setUpload({ file: null, version: '', notes: '' })}>Upload MSI</Button>
          <Button color="red" variant="light" onClick={() => setActing({ id: null, action: 'halt' })}>Halt all updates</Button>
        </Group>
      </Group>
      <Text size="sm" c="dimmed">Each manifest is signed by the platform update key; agents verify it and the package hash, health-check for 10 minutes and roll back on their own. Three failure reports pause a release.</Text>
      {releases.error && <ErrorBox error={releases.error} />}
      <Table highlightOnHover>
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
