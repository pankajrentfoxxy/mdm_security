import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Anchor, Button, Checkbox, Code, CopyButton, FileInput, Group, Modal, Paper, SegmentedControl, Select, SimpleGrid, Stack, Table, Text, TextInput, Textarea,
} from '@mantine/core';
import {
  IconAlertTriangle, IconApps, IconCircleCheck, IconDownload, IconHelpCircle, IconMailForward, IconMapPin, IconMapPinOff, IconSearch, IconUpload,
} from '@tabler/icons-react';
import { api, download, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { StepUpHint } from './Commands';
import { navigate } from './router';
import { formatIst } from './time';
import { EmptyState, PageHeader, Section, StatCard, Status } from './ui';

// ADR-0025: Lost mode and location, installed software, alert delivery, bulk import/export, compliance.

const okReason = (r: string) => r.trim().length >= 10;
const Reason = ({ value, onChange }: { value: string; onChange: (v: string) => void }) => (
  <Textarea label="Reason (recorded in the audit log)" description="At least 10 characters." value={value} onChange={(e) => onChange(e.currentTarget.value)} required autosize minRows={2} />
);

// ---------- Lost mode ----------

const LOST_STATE: Record<string, { tone: 'good' | 'warn' | 'bad' | 'neutral' | 'info'; text: string }> = {
  pending: { tone: 'info', text: 'Waiting to start' }, active: { tone: 'warn', text: 'On' }, ended: { tone: 'neutral', text: 'Ended' }, not_applied: { tone: 'neutral', text: 'Never started' },
};
const LOCATION_STATUS: Record<string, string> = {
  ok: 'Position received', windows_location_off: 'Location is switched off in Windows on this laptop', no_fix: 'Windows could not find a position',
  banner_not_shown: 'The location banner could not be shown, so no position was read',
};
const ENDED_BY: Record<string, string> = { console: 'Turned off here', no_longer_permitted: 'Ended automatically: no longer permitted' };

export function LostModePanel({ device, perms }: { device: Schemas['DeviceDetailDto']; perms: Set<string> }) {
  const id = device.id;
  const qc = useQueryClient();
  const modes = useQuery({ queryKey: ['lost-modes', id], refetchInterval: 30_000, queryFn: async () => (await api.GET('/v1/devices/{id}/lost-modes', { params: { path: { id } } })).data! });
  // Every read is written to the audit log, so positions load only when someone asks for them.
  const [shown, setShown] = useState(false);
  const positions = useQuery({
    queryKey: ['locations', id], enabled: shown, staleTime: Infinity, gcTime: 0,
    queryFn: async () => (await api.GET('/v1/devices/{id}/locations', { params: { path: { id } } })).data!,
  });
  const [asking, setAsking] = useState<'lost_mode_on' | 'lost_mode_off' | 'locate_now' | null>(null);
  const [category, setCategory] = useState('lost');
  const [reason, setReason] = useState('');
  const [ack, setAck] = useState(false);
  const send = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/commands', {
      params: { path: { id } },
      body: { type: asking!, reason, payload: (asking === 'lost_mode_on' ? { category } : null) as never, expires_in_seconds: null, business_critical_acknowledged: false },
    })).data!,
    onSuccess: () => { close(); void qc.invalidateQueries({ queryKey: ['lost-modes', id] }); void qc.invalidateQueries({ queryKey: ['commands'] }); },
  });
  const close = () => { setAsking(null); setReason(''); setAck(false); send.reset(); };
  const open = modes.data?.find((m) => m.state === 'pending' || m.state === 'active');
  const can = perms.has('command_request_sensitive');
  const title = asking === 'lost_mode_on' ? 'Turn on Lost mode' : asking === 'lost_mode_off' ? 'Turn off Lost mode' : 'Locate now';

  return (
    <Stack gap="lg">
      <Section title="Lost mode" description="For a laptop reported lost or stolen. While it is on, the laptop shares its location about every 15 minutes and shows a banner saying so to whoever uses it. Location is never read at any other time."
        actions={can && (open ? (
          <>
            {open.state === 'active' && <Button variant="default" leftSection={<IconMapPin size={16} />} onClick={() => setAsking('locate_now')}>Locate now</Button>}
            <Button variant="light" leftSection={<IconMapPinOff size={16} />} onClick={() => setAsking('lost_mode_off')}>Turn off</Button>
          </>
        ) : <Button variant="light" color="orange" leftSection={<IconMapPin size={16} />} onClick={() => setAsking('lost_mode_on')}>Turn on Lost mode…</Button>)}>
        {modes.error && <ErrorBox error={modes.error} />}
        {modes.data?.length === 0 && <EmptyState icon={IconMapPinOff} title="Lost mode has never been used on this device">No location has been collected.</EmptyState>}
        {!!modes.data?.length && (
          <Table.ScrollContainer minWidth={700}>
            <Table>
              <Table.Thead><Table.Tr><Table.Th>State</Table.Th><Table.Th>Reported as</Table.Th><Table.Th>Requested (IST)</Table.Th><Table.Th>Last attempt</Table.Th><Table.Th>Reason</Table.Th></Table.Tr></Table.Thead>
              <Table.Tbody>
                {modes.data.map((m) => (
                  <Table.Tr key={m.id}>
                    <Table.Td><Status tone={LOST_STATE[m.state]?.tone ?? 'neutral'}>{LOST_STATE[m.state]?.text ?? m.state}</Status>{m.ended_by && <Text size="xs" c="dimmed" mt={4}>{ENDED_BY[m.ended_by] ?? m.ended_by}, {formatIst(m.ended_at)}</Text>}</Table.Td>
                    <Table.Td>{m.category}</Table.Td>
                    <Table.Td style={{ whiteSpace: 'nowrap' }}>{formatIst(m.created_at)}</Table.Td>
                    <Table.Td><Text size="sm">{m.location_status ? LOCATION_STATUS[m.location_status] ?? m.location_status : 'None yet'}</Text>{m.location_status_at && <Text size="xs" c="dimmed">{formatIst(m.location_status_at)}</Text>}</Table.Td>
                    <Table.Td><Text size="sm" lineClamp={2}>{m.reason}</Text></Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        )}
      </Section>

      {perms.has('location_read') && !!modes.data?.length && (
        <Section title="Positions" description="Kept for 90 days. Each time you load them, that is recorded in the audit log with your name."
          actions={<Button variant="default" loading={positions.isFetching} onClick={() => (shown ? void positions.refetch() : setShown(true))}>{shown ? 'Load again' : 'Show positions'}</Button>}>
          {positions.error && <ErrorBox error={positions.error} />}
          {positions.data?.length === 0 && <EmptyState icon={IconMapPin} title="No position received yet">The laptop must be switched on, online, and have location turned on in Windows.</EmptyState>}
          {!!positions.data?.length && (
            <>
              <Table>
                <Table.Thead><Table.Tr><Table.Th>When (IST)</Table.Th><Table.Th>Position</Table.Th><Table.Th>Accurate to</Table.Th><Table.Th /></Table.Tr></Table.Thead>
                <Table.Tbody>
                  {positions.data.map((p) => (
                    <Table.Tr key={p.id}>
                      <Table.Td>{formatIst(p.captured_at)}</Table.Td>
                      <Table.Td className="ds-mono">{p.latitude.toFixed(5)}, {p.longitude.toFixed(5)}</Table.Td>
                      <Table.Td>about {p.accuracy_m.toLocaleString('en-IN')} m</Table.Td>
                      <Table.Td><Anchor size="sm" target="_blank" rel="noreferrer" href={`https://www.openstreetmap.org/?mlat=${p.latitude}&mlon=${p.longitude}#map=16/${p.latitude}/${p.longitude}`}>Open map</Anchor></Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
              <Text size="xs" c="dimmed" mt="sm">A position shows where the laptop was, not who had it. “Open map” sends that one position to openstreetmap.org.</Text>
            </>
          )}
        </Section>
      )}

      <Modal opened={!!asking} onClose={close} title={`${title}: ${device.rentfoxxy_asset_id}`} size="lg">
        <Stack>
          {asking === 'lost_mode_on' && (
            <>
              <Alert color="orange" title="What happens">
                A Security Approver other than you must approve it. The laptop then shows a banner, “Location is being shared with (your organisation) because this
                laptop was reported {category}”, and reports its position about every 15 minutes until you turn it off. It is not locked and nothing is wiped.
              </Alert>
              <SegmentedControl value={category} onChange={setCategory} data={[{ value: 'lost', label: 'Reported lost' }, { value: 'stolen', label: 'Reported stolen' }]} />
              <Text size="sm" c="dimmed">Needs location switched on in Organisation settings, the Recover plan, and a contract that tells the customer about it. Not for late payment or late return.</Text>
            </>
          )}
          {asking === 'lost_mode_off' && <Text size="sm">New positions are refused from this moment. The banner goes away the next time the laptop is online. No approval is needed.</Text>}
          {asking === 'locate_now' && <Text size="sm">The laptop reports its position as soon as it is online. The request expires after 24 hours.</Text>}
          <Reason value={reason} onChange={setReason} />
          {asking === 'lost_mode_on' && <Checkbox checked={ack} onChange={(e) => setAck(e.currentTarget.checked)} label="I have a report that this laptop is lost or stolen, and I have checked the device and customer." />}
          {send.error && <StepUpHint error={send.error} />}
          <Group justify="flex-end">
            <Button variant="default" onClick={close}>Cancel</Button>
            <Button onClick={() => send.mutate()} loading={send.isPending} disabled={!okReason(reason) || (asking === 'lost_mode_on' && !ack)}>{title}</Button>
          </Group>
        </Stack>
      </Modal>
    </Stack>
  );
}

// ---------- Installed software ----------

const NotCollected = () => (
  <EmptyState icon={IconApps} title="No software list">
    Software inventory is off until an admin switches it on in Organisation settings. After that, each laptop sends its list once a day.
  </EmptyState>
);

export function DeviceSoftware({ id }: { id: string }) {
  const s = useQuery({ queryKey: ['software', id], queryFn: async () => (await api.GET('/v1/devices/{id}/software', { params: { path: { id } } })).data! });
  return (
    <Section title="Installed software" description={s.data?.reported_at ? `Programs installed for all users of this laptop. Reported ${formatIst(s.data.reported_at)}.` : undefined}>
      {s.error && <ErrorBox error={s.error} />}
      {s.data?.items.length === 0 && <NotCollected />}
      {!!s.data?.items.length && (
        <Table>
          <Table.Thead><Table.Tr><Table.Th>Program</Table.Th><Table.Th>Version</Table.Th><Table.Th>Publisher</Table.Th></Table.Tr></Table.Thead>
          <Table.Tbody>{s.data.items.map((i) => <Table.Tr key={`${i.name} ${i.version}`}><Table.Td>{i.name}</Table.Td><Table.Td>{i.version ?? '—'}</Table.Td><Table.Td>{i.publisher ?? '—'}</Table.Td></Table.Tr>)}</Table.Tbody>
        </Table>
      )}
    </Section>
  );
}

export function SoftwarePage() {
  const [text, setText] = useState('');
  const [q, setQ] = useState('');
  const [pick, setPick] = useState<Schemas['SoftwareSummaryDto'] | null>(null);
  const list = useQuery({ queryKey: ['software', 'fleet', q], queryFn: async () => (await api.GET('/v1/software', { params: { query: { q: q || undefined } } })).data! });
  const devices = useQuery({
    queryKey: ['software', 'devices', pick?.name, pick?.version], enabled: !!pick,
    queryFn: async () => (await api.GET('/v1/software/devices', { params: { query: { name: pick!.name, version: pick!.version ?? undefined } } })).data!,
  });
  return (
    <>
      <PageHeader title="Software" description="Programs installed for all users, across every laptop that reports them. Use it to find old or unwanted versions. Usage is never tracked." />
      <Stack>
        <form onSubmit={(e) => { e.preventDefault(); setQ(text.trim()); }} role="search">
          <Group align="flex-end">
            <TextInput label="Search" placeholder="Program or publisher" value={text} onChange={(e) => setText(e.currentTarget.value)} leftSection={<IconSearch size={16} />} w={320} />
            <Button type="submit" variant="default">Search</Button>
          </Group>
        </form>
        {list.error && <ErrorBox error={list.error} />}
        <Paper p={list.data?.length ? 0 : 'lg'} style={{ overflow: 'hidden' }}>
          {list.data?.length === 0 && (q ? <EmptyState icon={IconSearch} title="Nothing matches">Try a shorter name.</EmptyState> : <NotCollected />)}
          {!!list.data?.length && (
            <Table highlightOnHover>
              <Table.Thead><Table.Tr><Table.Th>Program</Table.Th><Table.Th>Version</Table.Th><Table.Th>Publisher</Table.Th><Table.Th ta="right">Laptops</Table.Th></Table.Tr></Table.Thead>
              <Table.Tbody>
                {list.data.map((s) => (
                  <Table.Tr key={`${s.name} ${s.version}`}>
                    <Table.Td><Text size="sm" fw={600}>{s.name}</Text></Table.Td><Table.Td>{s.version ?? '—'}</Table.Td><Table.Td>{s.publisher ?? '—'}</Table.Td>
                    <Table.Td ta="right"><Anchor component="button" onClick={() => setPick(s)} aria-label={`Show the laptops with ${s.name} ${s.version ?? ''}`}>{s.devices.toLocaleString('en-IN')}</Anchor></Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          )}
        </Paper>
        {list.data?.length === 500 && <Text size="sm" c="dimmed">Showing the 500 most common. Search to find others.</Text>}
      </Stack>
      <Modal opened={!!pick} onClose={() => setPick(null)} title={pick && `${pick.name} ${pick.version ?? ''}`}>
        {devices.error && <ErrorBox error={devices.error} />}
        <Stack gap="xs">
          {devices.data?.map((d) => (
            <Group key={d.device_id} justify="space-between">
              <Anchor component="button" onClick={() => navigate(`/devices/${d.device_id}/software`)}>{d.asset_id ?? d.device_id.slice(0, 8)}</Anchor>
              <Text size="xs" c="dimmed">Reported {formatIst(d.reported_at)}</Text>
            </Group>
          ))}
        </Stack>
      </Modal>
    </>
  );
}

// ---------- Compliance ----------

const CHECKS: Record<string, string> = {
  disk_encryption: 'Disk encryption on for every drive', antivirus: 'Microsoft Defender real-time protection on', firewall: 'Windows firewall on', secure_boot: 'Secure Boot on',
  windows_supported: 'Windows version still supported', recent_update: 'Windows update in the last 45 days',
};

export function Compliance() {
  const c = useQuery({ queryKey: ['compliance'], queryFn: async () => (await api.GET('/v1/fleet/compliance')).data! });
  const d = c.data;
  const n = (v: number) => v.toLocaleString('en-IN');
  return (
    <Section title="Security baseline" description="What laptops with the agent last reported about themselves. Nothing is changed on them. “Not known” is never counted as passing.">
      {c.error && <ErrorBox error={c.error} />}
      {d && (
        <Stack>
          <SimpleGrid cols={{ base: 1, xs: 3 }}>
            <StatCard label="Meet every check" value={n(d.compliant)} hint={`of ${n(d.devices)} laptops`} icon={IconCircleCheck} color="green" />
            <StatCard label="Need attention" value={n(d.needs_attention)} hint="At least one check fails" icon={IconAlertTriangle} color={d.needs_attention ? 'orange' : 'green'} />
            <StatCard label="Not fully known" value={n(d.unknown)} hint="Nothing fails, but something was not reported" icon={IconHelpCircle} color="gray" />
          </SimpleGrid>
          <Table>
            <Table.Thead><Table.Tr><Table.Th>Check</Table.Th><Table.Th ta="right">Pass</Table.Th><Table.Th ta="right">Fail</Table.Th><Table.Th ta="right">Not known</Table.Th></Table.Tr></Table.Thead>
            <Table.Tbody>
              {d.checks.map((k) => (
                <Table.Tr key={k.check}>
                  <Table.Td>{CHECKS[k.check] ?? k.check}</Table.Td><Table.Td ta="right">{n(k.passing)}</Table.Td>
                  <Table.Td ta="right">{k.failing ? <Status tone="warn" size="sm">{n(k.failing)}</Status> : 0}</Table.Td><Table.Td ta="right" c="dimmed">{n(k.unknown)}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
          <Text size="xs" c="dimmed">To see which laptops fail, use Export on the Devices page. A laptop with another antivirus shows Defender as off.</Text>
        </Stack>
      )}
    </Section>
  );
}

// ---------- Bulk import and export ----------

const TEMPLATE = 'asset_id,serial_number,manufacturer,model,business_critical\nLAP-0001,ABC1234,Dell Inc.,Latitude 5440,no\n';

export function ImportDevices() {
  const qc = useQueryClient();
  const [open, setOpen] = useState(false);
  const [file, setFile] = useState<File | null>(null);
  const [reason, setReason] = useState('');
  const run = useMutation({
    mutationFn: async (dryRun: boolean) => (await api.POST('/v1/devices/import', { body: { csv: await file!.text(), dry_run: dryRun, reason } })).data!,
    onSuccess: (r) => { if (r.applied) { void qc.invalidateQueries({ queryKey: ['devices'] }); void qc.invalidateQueries({ queryKey: ['fleet'] }); } },
  });
  const r = run.data;
  const close = () => { setOpen(false); setFile(null); setReason(''); run.reset(); };
  const ready = r && !r.applied && r.errors.length === 0;
  return (
    <>
      <Button variant="default" leftSection={<IconUpload size={16} />} onClick={() => setOpen(true)}>Import</Button>
      <Modal opened={open} onClose={close} title="Import devices from a CSV file" size="lg">
        {r?.applied ? (
          <Stack><Alert color="green" title="Imported">{r.new} added. {r.unchanged} were already registered and did not change.</Alert><Button onClick={close}>Done</Button></Stack>
        ) : (
          <Stack>
            <Text size="sm">Up to 2,000 laptops per file. The file is checked first, and nothing is added until every row is right.{' '}
              <Anchor download="devices-template.csv" href={`data:text/csv;charset=utf-8,${encodeURIComponent(TEMPLATE)}`}>Download a template</Anchor></Text>
            <FileInput label="CSV file" accept=".csv,text/csv" value={file} onChange={(f) => { setFile(f); run.reset(); }} placeholder="Choose a file" required />
            <Reason value={reason} onChange={setReason} />
            {run.error && <ErrorBox error={run.error} />}
            {!!r?.errors.length && (
              <Alert color="red" title={`${r.errors.length}${r.errors.length >= 100 ? ' or more' : ''} problem${r.errors.length > 1 ? 's' : ''} to fix. Nothing was added.`}>
                <Table>
                  <Table.Tbody>{r.errors.map((e, i) => <Table.Tr key={i}><Table.Td w={80}>Line {e.line}</Table.Td><Table.Td>{e.message}</Table.Td></Table.Tr>)}</Table.Tbody>
                </Table>
              </Alert>
            )}
            {ready && <Alert color="green" title="The file is fine">{r.new} new. {r.unchanged} already registered, which will not change.</Alert>}
            <Group justify="flex-end">
              <Button variant="default" onClick={close}>Cancel</Button>
              <Button onClick={() => run.mutate(!ready)} loading={run.isPending} disabled={!file || !okReason(reason) || (ready && r.new === 0)}>{ready ? `Add ${r.new} devices` : 'Check file'}</Button>
            </Group>
          </Stack>
        )}
      </Modal>
    </>
  );
}

export function ExportDevices() {
  const [open, setOpen] = useState(false);
  const [reason, setReason] = useState('');
  const run = useMutation({
    mutationFn: () => download(`/v1/fleet/export?${new URLSearchParams({ reason })}`, `devisafe-devices-${new Date().toLocaleDateString('en-CA')}.csv`),
    onSuccess: () => { setOpen(false); setReason(''); },
  });
  return (
    <>
      <Button variant="default" leftSection={<IconDownload size={16} />} onClick={() => setOpen(true)}>Export</Button>
      <Modal opened={open} onClose={() => setOpen(false)} title="Export all devices">
        <Stack>
          <Text size="sm">A CSV file with every device: asset, stage, last report, customer, agent and Windows version, security checks and open alerts. It contains customer names, so store it safely. It never contains positions.</Text>
          <Reason value={reason} onChange={setReason} />
          {run.error && <StepUpHint error={run.error} />}
          <Button onClick={() => run.mutate()} disabled={!okReason(reason)} loading={run.isPending}>Export</Button>
        </Stack>
      </Modal>
    </>
  );
}

// ---------- Alert delivery ----------

const DELIVERY_ERROR: Record<string, string> = {
  unreachable: 'The address did not answer', target_not_public: 'The address is not on the public internet', email_not_configured: 'No mail server is set up', channel_disabled: 'Turned off before it was sent',
};

export function AlertChannels() {
  const qc = useQueryClient();
  const list = useQuery({ queryKey: ['alert-channels'], refetchInterval: 15_000, queryFn: async () => (await api.GET('/v1/alert-channels')).data! });
  const refresh = () => void qc.invalidateQueries({ queryKey: ['alert-channels'] });
  const empty = { kind: 'email', name: '', target: '', min_severity: 'high', reason: '' };
  const [add, setAdd] = useState<typeof empty | null>(null);
  const [off, setOff] = useState<{ id: string; reason: string } | null>(null);
  const create = useMutation({
    mutationFn: async () => (await api.POST('/v1/alert-channels', { body: add! })).data!,
    onSuccess: (r) => { refresh(); if (!r.signing_secret) setAdd(null); },
  });
  const test = useMutation({ mutationFn: async (id: string) => (await api.POST('/v1/alert-channels/{id}/test', { params: { path: { id } } })).response.ok, onSuccess: refresh });
  const disable = useMutation({
    mutationFn: async () => (await api.POST('/v1/alert-channels/{id}/disable', { params: { path: { id: off!.id } }, body: { reason: off!.reason } })).data!,
    onSuccess: () => { setOff(null); refresh(); },
  });
  const closeAdd = () => { setAdd(null); create.reset(); };
  const secret = create.data?.signing_secret;
  return (
    <Section title="Send alerts to" description="Get alerts by email or in your own tools, so nobody has to watch the console. A message names the device and the problem; details stay here. The same alert on the same device is sent once in 15 minutes."
      actions={<Button variant="default" onClick={() => setAdd(empty)}>Add</Button>}>
      {list.error && <ErrorBox error={list.error} />}
      {test.error && <ErrorBox error={test.error} />}
      {list.data?.length === 0 && <EmptyState icon={IconMailForward} title="Alerts only appear in the console">Add an email address or a webhook.</EmptyState>}
      {!!list.data?.length && (
        <Table.ScrollContainer minWidth={760}>
          <Table>
            <Table.Thead><Table.Tr><Table.Th>Name</Table.Th><Table.Th>Sends to</Table.Th><Table.Th>From severity</Table.Th><Table.Th>Delivery</Table.Th><Table.Th /></Table.Tr></Table.Thead>
            <Table.Tbody>
              {list.data.map((c) => {
                const failing = !!c.last_error_at && (!c.last_delivered_at || c.last_error_at > c.last_delivered_at);
                return (
                  <Table.Tr key={c.id}>
                    <Table.Td><Text size="sm" fw={600}>{c.name}</Text></Table.Td>
                    <Table.Td><Text size="sm">{c.target}</Text><Text size="xs" c="dimmed">{c.kind}</Text></Table.Td>
                    <Table.Td>{c.min_severity}</Table.Td>
                    <Table.Td>
                      {!c.enabled ? <Status tone="neutral" size="sm">Off</Status> : failing ? <Status tone="bad" size="sm">Failing</Status> : c.last_delivered_at ? <Status tone="good" size="sm">Working</Status> : <Status tone="neutral" size="sm">Nothing sent yet</Status>}
                      {c.enabled && failing && <Text size="xs" c="dimmed" mt={4}>{DELIVERY_ERROR[c.last_error ?? ''] ?? c.last_error}, {formatIst(c.last_error_at)}</Text>}
                      {c.last_delivered_at && <Text size="xs" c="dimmed">Last delivered {formatIst(c.last_delivered_at)}</Text>}
                      {c.pending > 0 && <Text size="xs" c="dimmed">{c.pending} waiting</Text>}
                    </Table.Td>
                    <Table.Td>{c.enabled && <Group gap="xs" wrap="nowrap">
                      <Button size="xs" variant="default" loading={test.isPending && test.variables === c.id} onClick={() => test.mutate(c.id)}>Send test</Button>
                      <Button size="xs" variant="subtle" color="orange" onClick={() => setOff({ id: c.id, reason: '' })}>Turn off</Button>
                    </Group>}</Table.Td>
                  </Table.Tr>
                );
              })}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
      <Modal opened={!!add} onClose={closeAdd} title="Send alerts to">
        {secret ? (
          <Stack>
            <Alert color="yellow" title="Signing secret, shown once">Put this in the system that receives the webhook, so it can check that messages come from Devisafe Everywhere.</Alert>
            <Code block>{secret}</Code>
            <CopyButton value={secret}>{({ copied, copy }) => <Button variant="default" onClick={copy}>{copied ? 'Copied' : 'Copy'}</Button>}</CopyButton>
            <Button onClick={closeAdd}>Done</Button>
          </Stack>
        ) : add && (
          <Stack>
            <SegmentedControl value={add.kind} onChange={(kind) => setAdd({ ...add, kind, target: '' })} data={[{ value: 'email', label: 'Email' }, { value: 'webhook', label: 'Webhook' }]} />
            <TextInput label="Name" placeholder="IT help desk" value={add.name} onChange={(e) => setAdd({ ...add, name: e.currentTarget.value })} maxLength={100} required />
            <TextInput label={add.kind === 'email' ? 'Email address' : 'Address (https)'} type={add.kind === 'email' ? 'email' : 'url'} value={add.target} onChange={(e) => setAdd({ ...add, target: e.currentTarget.value })} required />
            <Select label="Send alerts from this severity up" data={['low', 'medium', 'high', 'critical']} value={add.min_severity} onChange={(v) => setAdd({ ...add, min_severity: v ?? 'high' })} allowDeselect={false} />
            <Reason value={add.reason} onChange={(reason) => setAdd({ ...add, reason })} />
            {create.error && <StepUpHint error={create.error} />}
            <Button onClick={() => create.mutate()} loading={create.isPending} disabled={!add.name.trim() || !add.target.trim() || !okReason(add.reason)}>Add</Button>
          </Stack>
        )}
      </Modal>
      <Modal opened={!!off} onClose={() => setOff(null)} title="Stop sending alerts here">
        {off && (
          <Stack>
            <Reason value={off.reason} onChange={(reason) => setOff({ ...off, reason })} />
            {disable.error && <ErrorBox error={disable.error} />}
            <Button color="orange" onClick={() => disable.mutate()} loading={disable.isPending} disabled={!okReason(off.reason)}>Turn off</Button>
          </Stack>
        )}
      </Modal>
    </Section>
  );
}
