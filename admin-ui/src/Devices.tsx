import { useState } from 'react';
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Anchor, Badge, Button, Checkbox, Code, CopyButton, Group, Loader, Modal, Paper, SegmentedControl, Select, SimpleGrid, Stack, Table, Tabs, Text,
  TextInput, Textarea, ThemeIcon, Title,
} from '@mantine/core';
import {
  IconActivity, IconApps, IconArrowLeft, IconCpu, IconDeviceLaptop, IconLock, IconMapPin, IconPlus, IconRefresh, IconSearch, IconShieldCheck, IconTimeline,
} from '@tabler/icons-react';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { HeartbeatTimeline } from './HeartbeatTimeline';
import { RequestCommand, StateBadge, commandLabel } from './Commands';
import { HardwareBaseline, Lifecycle, ProtectionChecklist, SeverityBadge, UpdateSettings } from './Protection';
import { DeviceEscrow, DeviceLocks, RequestVendorLock } from './VendorLock';
import { WipePanel } from './Wipe';
import { DeviceSoftware, ExportDevices, ImportDevices, LostModePanel } from './Tracking';
import { alertTitle } from './alertText';
import { navigate, useRoute } from './router';
import { lifecycleLabel, termsFor } from './terms';
import { formatIst } from './time';
import { EmptyState, Facts, Help, PageHeader, Section, Status } from './ui';

// Neutral wording only: presence describes missed reports, never theft or intent.
const PRESENCE: Record<string, { label: string; tone: 'good' | 'warn' | 'neutral' }> = {
  online: { label: 'Online', tone: 'good' },
  stale: { label: 'Missed reports', tone: 'warn' },
  offline: { label: 'Silent 24 h+', tone: 'neutral' },
  never_seen: { label: 'Never reported', tone: 'neutral' },
};

export function PresenceBadge({ presence }: { presence: string }) {
  const p = PRESENCE[presence] ?? { label: presence, tone: 'neutral' as const };
  return <Status tone={p.tone}>{p.label}</Status>;
}

const label = (s: string) => s.replaceAll('_', ' ');
// The agent endpoint is this console's host on the agent port (dev: the local API's agent port).
const AGENT_URL = import.meta.env.DEV ? 'https://localhost:5443/' : `https://${window.location.hostname}:8443/`;
const POWER: Record<string, string> = { ac: 'Plugged in', battery: 'On battery' };
const NETWORK: Record<string, string> = { wired: 'Wired', wifi: 'Wi-Fi', cellular: 'Mobile data', none: 'No network' };
const MANAGED_BY: Record<string, string> = { rdc_only: 'Devisafe Everywhere only', co_managed: "Shared with the customer's IT", customer_mdm: "The customer's own MDM" };
const LIFECYCLES = ['in_stock', 'provisioning', 'qc_passed', 'dispatched', 'returned', 'reimaging', 'decommissioned'];

export function DeviceList({ me, canRegister, onOpen }: { me: Schemas['MeDto']; canRegister: boolean; onOpen: (id: string) => void }) {
  const t = termsFor(me);
  const { query } = useRoute();
  const [presence, setPresence] = useState<string>(query.get('presence') ?? 'all');
  const [lifecycle, setLifecycle] = useState<string | null>(query.get('lifecycle') ?? null);
  const [q, setQ] = useState(query.get('q') ?? '');
  const [registering, setRegistering] = useState(false);
  const fleet = useQuery({ queryKey: ['fleet'], queryFn: async () => (await api.GET('/v1/fleet/summary')).data!, retry: false });
  const devices = useInfiniteQuery({
    queryKey: ['devices', presence, lifecycle, q],
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last: Schemas['PageOfDeviceListItemDto']) => last.next_cursor ?? undefined,
    queryFn: async ({ pageParam }) => (await api.GET('/v1/devices', {
      params: { query: { presence: presence === 'all' ? undefined : presence, lifecycle_state: lifecycle ?? undefined, q: q.trim() || undefined, cursor: pageParam, limit: 50 } },
    })).data!,
  });
  const rows = devices.data?.pages.flatMap((p) => p.items) ?? [];
  const f = fleet.data;
  const count = (n?: number) => (n == null ? '' : ` (${n.toLocaleString('en-IN')})`);

  return (
    <>
      <PageHeader title="Devices" description="Every laptop your organisation manages. Click one to see its health, protection and history."
        actions={<><ExportDevices />{canRegister && <><ImportDevices /><Button leftSection={<IconPlus size={16} />} onClick={() => setRegistering(true)}>Add a device</Button></>}</>} />
      <Stack>
        <Paper p="md">
          <Group align="flex-end" gap="md" wrap="wrap">
            <TextInput label="Search" placeholder="Asset ID, serial number or model" value={q} onChange={(e) => setQ(e.currentTarget.value)}
              leftSection={<IconSearch size={16} />} w={320} />
            <div>
              <Text size="sm" fw={500} mb={4}>Reporting</Text>
              <SegmentedControl value={presence} onChange={setPresence} data={[
                { value: 'all', label: `All${count(f?.total)}` },
                { value: 'online', label: `Online${count(f?.online)}` },
                { value: 'stale', label: `Missed${count(f?.stale)}` },
                { value: 'offline', label: `Silent${count(f?.offline)}` },
              ]} />
            </div>
            <Select label="Stage" placeholder="Any stage" clearable value={lifecycle} onChange={setLifecycle} w={220}
              data={LIFECYCLES.map((l) => ({ value: l, label: lifecycleLabel(l, t) }))} />
          </Group>
        </Paper>
        {devices.error && <ErrorBox error={devices.error} />}
        <Paper p={0} style={{ overflow: 'hidden' }}>
          {devices.isLoading ? <Group justify="center" p="xl"><Loader /></Group> : rows.length === 0 ? (
            <EmptyState icon={IconDeviceLaptop} title="No devices match" action={canRegister && <Button variant="light" onClick={() => setRegistering(true)}>Add a device</Button>}>
              {q || lifecycle || presence !== 'all' ? 'Try clearing the search or filters.' : 'Add your first device, then install the agent on it from "Set up new devices".'}
            </EmptyState>
          ) : (
            <Table.ScrollContainer minWidth={900}>
              <Table highlightOnHover>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>Device</Table.Th><Table.Th>Serial</Table.Th><Table.Th>Reporting</Table.Th><Table.Th>Stage</Table.Th>
                    <Table.Th>Agent</Table.Th><Table.Th>Last report (IST)</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {rows.map((d) => (
                    <Table.Tr key={d.id} className="ds-row-link" onClick={() => onOpen(d.id)} tabIndex={0} onKeyDown={(e) => { if (e.key === 'Enter') onOpen(d.id); }}>
                      <Table.Td>
                        <Group gap="sm" wrap="nowrap">
                          <ThemeIcon variant="light" color="ds" radius="md" size={36}><IconDeviceLaptop size={20} stroke={1.6} /></ThemeIcon>
                          <div>
                            <Text size="sm" fw={700}>{d.rentfoxxy_asset_id}{d.business_critical && <Badge ml={6} size="xs" color="orange">business critical</Badge>}</Text>
                            <Text size="xs" c="dimmed">{d.manufacturer} {d.model}</Text>
                          </div>
                        </Group>
                      </Table.Td>
                      <Table.Td><Text size="sm" className="ds-mono">{d.serial_number}</Text></Table.Td>
                      <Table.Td><PresenceBadge presence={d.presence} /></Table.Td>
                      <Table.Td><Text size="sm">{lifecycleLabel(d.lifecycle_state, t)}</Text></Table.Td>
                      <Table.Td>{d.enrolled ? <Status tone="good" size="sm">Installed</Status> : <Status tone="neutral" size="sm">Not installed</Status>}</Table.Td>
                      <Table.Td style={{ whiteSpace: 'nowrap' }}><Text size="sm">{formatIst(d.last_seen_at)}</Text></Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          )}
        </Paper>
        {devices.hasNextPage && (
          <Group justify="center"><Button variant="default" onClick={() => void devices.fetchNextPage()} loading={devices.isFetchingNextPage}>Show more devices</Button></Group>
        )}
      </Stack>
      <RegisterDevice opened={registering} onClose={() => setRegistering(false)} assetLabel={t.assetId} />
    </>
  );
}

function RegisterDevice({ opened, onClose, assetLabel }: { opened: boolean; onClose: () => void; assetLabel: string }) {
  const qc = useQueryClient();
  const [form, setForm] = useState({ rentfoxxy_asset_id: '', serial_number: '', manufacturer: '', model: '', business_critical: false });
  const set = (k: keyof typeof form) => (e: React.ChangeEvent<HTMLInputElement>) => setForm({ ...form, [k]: e.currentTarget.value });
  const register = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices', { body: { ...form, reason: null } })).data!,
    onSuccess: (d) => { void qc.invalidateQueries({ queryKey: ['devices'] }); onClose(); navigate(`/devices/${d.id}`); },
  });
  return (
    <Modal opened={opened} onClose={onClose} title="Add a device" size="md">
      <Stack>
        <Text size="sm" c="dimmed">Register the laptop first. Then install the agent on it from "Set up new devices".</Text>
        <TextInput label={assetLabel} description="Your own reference for this laptop" required value={form.rentfoxxy_asset_id} onChange={set('rentfoxxy_asset_id')} />
        <TextInput label="Serial number" description="As shown in the BIOS or on the label underneath" required value={form.serial_number} onChange={set('serial_number')} />
        <SimpleGrid cols={2}>
          <TextInput label="Make" placeholder="Dell, HP, Lenovo…" required value={form.manufacturer} onChange={set('manufacturer')} />
          <TextInput label="Model" placeholder="Latitude 5440" required value={form.model} onChange={set('model')} />
        </SimpleGrid>
        <Checkbox label="Business critical (extra warning before anyone locks it)" checked={form.business_critical}
          onChange={(e) => setForm({ ...form, business_critical: e.currentTarget.checked })} />
        {register.error && <ErrorBox error={register.error} />}
        <Button loading={register.isPending} onClick={() => register.mutate()}>Add device</Button>
      </Stack>
    </Modal>
  );
}

type Inventory = {
  bios_version?: string; cpu?: string; ram_bytes?: number; secure_boot?: string; tpm?: { present: boolean; version?: string | null };
  bitlocker_volumes?: { mount_point: string; protection: string }[]; disks?: { model?: string; size_bytes: number }[];
  domain_joined?: boolean; entra_joined?: boolean; mdm_enrolled?: boolean | null; user_logged_on?: boolean;
};

const gb = (b?: number | null) => (b ? `${Math.round(b / 1e9)} GB` : '—');
const yesNo = (v?: boolean | null) => (v === undefined || v === null ? 'Unknown' : v ? 'Yes' : 'No');
const TABS = ['overview', 'security', 'lock', 'location', 'hardware', 'software', 'activity', 'lifecycle'] as const;

export function DeviceDetail({ id, tab, me, perms, onBack }: { id: string; tab?: string; me: Schemas['MeDto']; perms: Set<string>; onBack: () => void }) {
  const t = termsFor(me);
  const detail = useQuery({ queryKey: ['device', id], queryFn: async () => (await api.GET('/v1/devices/{id}', { params: { path: { id } } })).data!, refetchInterval: 30_000 });
  if (detail.error) return <ErrorBox error={detail.error} />;
  const d = detail.data;
  if (!d) return <Group justify="center" p="xl"><Loader /></Group>;
  const hb = d.latest_heartbeat;
  const active = (TABS as readonly string[]).includes(tab ?? '') ? tab! : 'overview';
  const a = d.assignment;

  return (
    <>
      <Anchor component="button" onClick={onBack} size="sm" mb="sm"><Group gap={4}><IconArrowLeft size={14} /> All devices</Group></Anchor>
      <Paper p="lg" mb="lg">
        <Group justify="space-between" align="flex-start" wrap="wrap" gap="md">
          <Group gap="md" wrap="nowrap">
            <ThemeIcon variant="light" color="ds" radius="lg" size={56}><IconDeviceLaptop size={32} stroke={1.5} /></ThemeIcon>
            <div>
              <Group gap="xs">
                <Title order={2} fz={24}>{d.rentfoxxy_asset_id}</Title>
                <PresenceBadge presence={d.presence} />
                {d.open_alerts > 0 && <Badge color="orange" style={{ cursor: 'pointer' }} onClick={() => navigate(`/devices/${id}/activity`)}>{d.open_alerts} open alert{d.open_alerts > 1 ? 's' : ''}</Badge>}
                {d.business_critical && <Badge color="orange" variant="outline">business critical</Badge>}
              </Group>
              <Text c="dimmed" size="sm" mt={2}>{d.manufacturer} {d.model} · serial <span className="ds-mono">{d.serial_number}</span></Text>
              <Text size="sm" mt={4}>
                {lifecycleLabel(d.lifecycle_state, t)}{a && <> · <b>{a.customer_name}</b> ({t.contract} {a.erp_contract_id})</>}
              </Text>
            </div>
          </Group>
          <Group gap="sm">
            <RequestCommand device={d} perms={perms} />
            <RequestVendorLock device={d} perms={perms} />
          </Group>
        </Group>
      </Paper>

      {hb && !hb.os_supported && (
        <Alert color="yellow" title="Windows version is out of support" mb="md">{hb.os_edition} {hb.os_build} is older than the supported minimum. Nothing is blocked; plan an update.</Alert>
      )}

      <Tabs value={active} onChange={(v) => navigate(`/devices/${id}${v === 'overview' ? '' : `/${v}`}`)} keepMounted={false}>
        <Tabs.List mb="lg">
          <Tabs.Tab value="overview" leftSection={<IconTimeline size={16} />}>Overview</Tabs.Tab>
          <Tabs.Tab value="security" leftSection={<IconShieldCheck size={16} />}>Security</Tabs.Tab>
          <Tabs.Tab value="lock" leftSection={<IconLock size={16} />}>Lock and recovery</Tabs.Tab>
          <Tabs.Tab value="location" leftSection={<IconMapPin size={16} />}>Lost mode</Tabs.Tab>
          <Tabs.Tab value="hardware" leftSection={<IconCpu size={16} />}>Hardware</Tabs.Tab>
          <Tabs.Tab value="software" leftSection={<IconApps size={16} />}>Software</Tabs.Tab>
          <Tabs.Tab value="activity" leftSection={<IconActivity size={16} />}>Activity</Tabs.Tab>
          <Tabs.Tab value="lifecycle" leftSection={<IconRefresh size={16} />}>Lifecycle</Tabs.Tab>
        </Tabs.List>

        <Tabs.Panel value="overview"><Overview d={d} t={t} /></Tabs.Panel>
        <Tabs.Panel value="security">
          <SimpleGrid cols={{ base: 1, lg: 2 }} spacing="lg"><ProtectionChecklist device={d} /><DeviceEscrow device={d} perms={perms} /></SimpleGrid>
        </Tabs.Panel>
        <Tabs.Panel value="lock"><Stack gap="lg"><DeviceLocks device={d} perms={perms} /><WipePanel device={d} perms={perms} meId={me.id} /></Stack></Tabs.Panel>
        <Tabs.Panel value="location"><LostModePanel device={d} perms={perms} /></Tabs.Panel>
        <Tabs.Panel value="software"><DeviceSoftware id={id} /></Tabs.Panel>
        <Tabs.Panel value="hardware">
          <Stack gap="lg"><Hardware d={d} /><HardwareBaseline device={d} perms={perms} /></Stack>
        </Tabs.Panel>
        <Tabs.Panel value="activity"><Activity id={id} /></Tabs.Panel>
        <Tabs.Panel value="lifecycle">
          <SimpleGrid cols={{ base: 1, lg: 2 }} spacing="lg">
            <Lifecycle device={d} perms={perms} />
            {perms.has('lifecycle_manage') && <UpdateSettings id={id} />}
          </SimpleGrid>
        </Tabs.Panel>
      </Tabs>
      <Text size="xs" c="dimmed" mt="lg">Data as of {formatIst(d.as_of)}. Refreshes every 30 seconds.</Text>
    </>
  );
}

function Overview({ d, t }: { d: Schemas['DeviceDetailDto']; t: ReturnType<typeof termsFor> }) {
  const timeline = useQuery({
    queryKey: ['device', d.id, 'heartbeats'],
    queryFn: async () => (await api.GET('/v1/devices/{id}/heartbeats', { params: { path: { id: d.id }, query: { hours: 48 } } })).data!,
  });
  const hb = d.latest_heartbeat;
  const a = d.assignment;
  return (
    <Stack gap="lg">
      <Section title={<Group gap={4}>Reports, last 48 hours<Help>The agent reports in every few minutes. An empty hour means no report arrived: the laptop was off, asleep or offline. It never means anything more by itself.</Help></Group>}
        description={`Last report ${formatIst(d.last_seen_at)}.`}>
        {timeline.data ? <HeartbeatTimeline buckets={timeline.data} /> : <Loader size="sm" />}
      </Section>
      <SimpleGrid cols={{ base: 1, lg: 3 }} spacing="lg">
        <Section title="Right now">
          {hb ? (
            <Facts items={[
              ['Windows', `${hb.os_edition} (${hb.os_build})`],
              ['Power', `${POWER[hb.power] ?? label(hb.power)}${hb.battery_percent != null ? `, battery ${hb.battery_percent}%` : ''}`],
              ['Network', NETWORK[hb.network] ?? label(hb.network)],
              ['Running for', `${Math.floor(hb.uptime_s / 3600)} h`],
              ['Agent', `${hb.agent_version} · ${label(hb.service_health)}`],
            ]} />
          ) : <Text size="sm" c="dimmed">No report yet. Install the agent from "Set up new devices".</Text>}
        </Section>
        <Section title={t.customer === 'employee' ? 'Assigned to' : 'With customer'}>
          {a ? (
            <Facts items={[
              [t.customer === 'employee' ? 'Employee' : 'Customer', a.customer_name],
              [t.contract === 'assignment' ? 'Assignment' : 'Contract', `${a.erp_contract_id} (${a.contract_status})`],
              ['Since', formatIst(a.dispatched_at)],
              ['Lock allowed', a.lock_allowed ? 'Yes' : 'No'],
              ['Messages allowed', a.notices_allowed ? 'Yes' : 'No'],
              ['Managed by', MANAGED_BY[a.management_model] ?? label(a.management_model)],
            ]} />
          ) : <Text size="sm" c="dimmed">Not with a {t.customer} right now.</Text>}
        </Section>
        <Section title="Device identity">
          {d.enrollment ? (
            <Facts cols={1} items={[
              ['Identity key', d.enrollment.key_protection === 'tpm' ? 'Protected by the security chip (TPM 2.0)' : 'Software-protected (no TPM)'],
              ['Certificate valid until', formatIst(d.enrollment.cert_not_after)],
              ['Agent installed', formatIst(d.enrollment.enrolled_at)],
            ]} />
          ) : <Text size="sm" c="dimmed">The agent is not installed.</Text>}
        </Section>
      </SimpleGrid>
    </Stack>
  );
}

function Hardware({ d }: { d: Schemas['DeviceDetailDto'] }) {
  const inv = (d.latest_inventory ?? null) as Inventory | null;
  return (
    <Section title="Hardware and software" description={d.inventory_captured_at ? `Reported ${formatIst(d.inventory_captured_at)}.` : undefined}>
      {inv ? (
        <Facts cols={3} items={[
          ['Processor', inv.cpu], ['Memory', inv.ram_bytes ? `${Math.round(inv.ram_bytes / 2 ** 30)} GB` : '—'], ['Disks', inv.disks?.map((x) => `${x.model ?? 'disk'} ${gb(x.size_bytes)}`).join(', ')],
          ['BIOS', `${d.hardware_revision?.bios_vendor ?? ''} ${inv.bios_version ?? ''}`.trim() || null],
          ['Security chip (TPM)', inv.tpm?.present ? `Present (${inv.tpm.version ?? 'unknown version'})` : 'Not present'],
          ['Secure Boot', inv.secure_boot && label(inv.secure_boot)],
          ['Disk encryption', inv.bitlocker_volumes?.map((v) => `${v.mount_point} ${v.protection}`).join(', ')],
          ['Company directory', `Domain ${yesNo(inv.domain_joined)} · Entra ${yesNo(inv.entra_joined)}`],
          ['Another MDM present', yesNo(inv.mdm_enrolled)],
        ]} />
      ) : <EmptyState icon={IconCpu} title="No hardware report yet">It arrives shortly after the agent is installed.</EmptyState>}
    </Section>
  );
}

function Activity({ id }: { id: string }) {
  const commands = useQuery({ queryKey: ['commands', 'device', id], queryFn: async () => (await api.GET('/v1/commands', { params: { query: { device_id: id, limit: 20 } } })).data! });
  const alerts = useQuery({ queryKey: ['alerts', 'device', id], queryFn: async () => (await api.GET('/v1/security-events', { params: { query: { device_id: id, limit: 20 } } })).data! });
  return (
    <SimpleGrid cols={{ base: 1, lg: 2 }} spacing="lg">
      <Section title="Alerts" description="Warnings raised for this device, newest first.">
        {alerts.data?.items.length === 0 ? <EmptyState icon={IconShieldCheck} title="No alerts for this device" /> : (
          <Table>
            <Table.Tbody>
              {alerts.data?.items.map((e) => (
                <Table.Tr key={e.id}>
                  <Table.Td w={90}><SeverityBadge severity={e.severity} /></Table.Td>
                  <Table.Td><Text size="sm" fw={600}>{alertTitle(e.type)}</Text><Text size="xs" c="dimmed">{formatIst(e.created_at)} · {e.status}</Text></Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )}
      </Section>
      <Section title="Commands" description="What was sent to this device and what happened.">
        {commands.data?.items.length === 0 ? <EmptyState icon={IconActivity} title="Nothing has been sent to this device" /> : (
          <Table highlightOnHover>
            <Table.Tbody>
              {commands.data?.items.map((c) => (
                <Table.Tr key={c.id} className="ds-row-link" onClick={() => navigate(`/commands/${c.id}`)}>
                  <Table.Td><Text size="sm" fw={600}>{commandLabel(c.type)}</Text><Text size="xs" c="dimmed">{formatIst(c.created_at)}</Text></Table.Td>
                  <Table.Td ta="right"><StateBadge state={c.state} /></Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )}
      </Section>
    </SimpleGrid>
  );
}

/** Today's provisioning queue: generate the single-use token, watch cert + heartbeat checks, record QC sign-off. */
export function QcScreen({ canCreateToken }: { canCreateToken: boolean }) {
  const qc = useQueryClient();
  const queue = useQuery({ queryKey: ['qc-queue'], refetchInterval: 15_000, queryFn: async () => (await api.GET('/v1/qc/queue')).data! });
  const devices = useQuery({
    queryKey: ['devices', 'awaiting-enrollment'],
    // New, reset for another use, or a token was made but not used (lost or expired).
    queryFn: async () => (await Promise.all(['in_stock', 'reimaging', 'provisioning'].map(async (s) =>
      (await api.GET('/v1/devices', { params: { query: { lifecycle_state: s, limit: 200 } } })).data!.items))).flat().filter((d) => !d.enrolled),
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
      <PageHeader title="Set up new devices" description="Install the agent on a laptop before it goes out, then check it works: certificate, first report and a test message on screen." />
      {canCreateToken && (
        <Paper p="lg">
          <Title order={5} mb="xs">Start provisioning</Title>
          <Group align="flex-end">
            <Select searchable placeholder="New or reset device" w={360} data={devices.data?.map((d) => ({ value: d.id, label: `${d.rentfoxxy_asset_id} · ${d.serial_number}` })) ?? []}
              onChange={(id) => id && createToken.mutate(id)} disabled={createToken.isPending} label="Generate an enrollment token for" />
          </Group>
          {createToken.error && <ErrorBox error={createToken.error} />}
          {token && (
            <Alert mt="md" color="blue" title="Enrollment token (shown once, valid 24 h, single use)">
              <Code block>{`msiexec /i rdc-agent.msi AGENT_ENDPOINT=${AGENT_URL} ENROLL_TOKEN=${token.token} /qn /l*v install.log`}</Code>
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
      <Text size="sm" c="dimmed">The test notice shows a fixed message on the laptop; close it there. QC needs certificate, heartbeat and test notice OK.</Text>
      <Table highlightOnHover>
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
