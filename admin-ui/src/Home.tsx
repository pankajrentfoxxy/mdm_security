import { useQuery } from '@tanstack/react-query';
import { Anchor, Badge, Button, Group, SimpleGrid, Stack, Table, Text } from '@mantine/core';
import {
  IconAlertTriangle, IconChecklist, IconCircleCheck, IconDeviceLaptop, IconPlugConnectedX, IconTerminal2, IconWifi, IconWifiOff,
} from '@tabler/icons-react';
import { api, type Schemas } from './api/client';
import { alertTitle } from './alertText';
import { navigate } from './router';
import { formatIst } from './time';
import { EmptyState, PageHeader, Section, StatCard, Status } from './ui';
import { SeverityBadge } from './Protection';
import { label } from './Commands';
import { roleLabel } from './Tenancy';

const greeting = () => {
  const h = Number(new Intl.DateTimeFormat('en-IN', { timeZone: 'Asia/Kolkata', hour: 'numeric', hour12: false }).format(new Date()));
  return h < 12 ? 'Good morning' : h < 17 ? 'Good afternoon' : 'Good evening';
};

/** Home: what needs attention today, for this person's roles. Every item links to where it can be handled. */
export function Home({ me, perms }: { me: Schemas['MeDto']; perms: Set<string> }) {
  const first = me.display_name.split(/[\s@]/)[0];
  const fleet = useQuery({ queryKey: ['fleet'], enabled: perms.has('fleet_read'), refetchInterval: 30_000,
    queryFn: async () => (await api.GET('/v1/fleet/summary')).data! });
  const urgent = useQuery({ queryKey: ['home', 'alerts'], enabled: perms.has('security_event_read'), refetchInterval: 30_000,
    queryFn: async () => (await api.GET('/v1/security-events', { params: { query: { status: 'open', severity: 'high', limit: 6 } } })).data! });
  const approvals = useQuery({ queryKey: ['home', 'approvals'], enabled: perms.has('command_approve'), refetchInterval: 30_000,
    queryFn: async () => (await api.GET('/v1/commands', { params: { query: { state: 'awaiting_approval', limit: 6 } } })).data! });
  const offline = useQuery({ queryKey: ['home', 'offline'], enabled: perms.has('device_read'),
    queryFn: async () => (await api.GET('/v1/devices', { params: { query: { presence: 'offline', limit: 6 } } })).data! });
  const f = fleet.data;
  const mine = approvals.data?.items.filter((c) => c.requested_by !== me.id) ?? [];
  const isPlatform = me.tenant?.is_platform;

  return (
    <>
      <PageHeader title={`${greeting()}, ${first}`}
        description={isPlatform ? 'You are in the platform workspace. Use Tenants to manage customer organisations.'
          : `Here is what needs attention across ${me.tenant?.display_name ?? 'your organisation'}'s devices today.`}
        eyebrow={<Group gap={6}>{me.roles.map((r) => <Badge key={r} size="sm" variant="outline">{roleLabel(r)}</Badge>)}</Group>} />

      <Stack gap="lg">
        {f && (
          <SimpleGrid cols={{ base: 1, xs: 2, lg: 4 }}>
            <StatCard label="Devices" value={f.total.toLocaleString('en-IN')} hint={`${f.enrolled.toLocaleString('en-IN')} with the agent installed`} icon={IconDeviceLaptop} onClick={() => navigate('/devices')} />
            <StatCard label="Online now" value={f.online.toLocaleString('en-IN')} hint="Reported in the last few minutes" icon={IconWifi} color="green" onClick={() => navigate('/devices?presence=online')} />
            <StatCard label="Not reporting" value={(f.stale + f.offline).toLocaleString('en-IN')} hint={`${f.offline} silent for over 24 hours`} icon={IconWifiOff} color="gray" onClick={() => navigate('/devices?presence=offline')} />
            <StatCard label="Open alerts" value={f.open_alerts.toLocaleString('en-IN')} hint="Warnings someone should look at" icon={IconAlertTriangle} color={f.open_alerts ? 'orange' : 'green'} onClick={() => navigate('/alerts')} />
          </SimpleGrid>
        )}

        <SimpleGrid cols={{ base: 1, lg: 2 }} spacing="lg">
          {perms.has('security_event_read') && (
            <Section title="Urgent alerts" description="High and critical warnings that are still open."
              actions={<Button variant="subtle" size="xs" onClick={() => navigate('/alerts')}>See all alerts</Button>}>
              {urgent.data?.items.length === 0 ? (
                <EmptyState icon={IconCircleCheck} title="Nothing urgent">No high or critical alerts are open.</EmptyState>
              ) : (
                <Table highlightOnHover>
                  <Table.Tbody>
                    {urgent.data?.items.map((a) => (
                      <Table.Tr key={a.id} className="ds-row-link" onClick={() => (a.device_id ? navigate(`/devices/${a.device_id}`) : navigate('/alerts'))}>
                        <Table.Td w={90}><SeverityBadge severity={a.severity} /></Table.Td>
                        <Table.Td>
                          <Text size="sm" fw={600}>{alertTitle(a.type)}</Text>
                          <Text size="xs" c="dimmed">{a.device_asset_id ?? 'Platform'} · {formatIst(a.created_at)}</Text>
                        </Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              )}
            </Section>
          )}

          {perms.has('command_approve') && (
            <Section title="Waiting for your approval" description="Risky actions someone else requested. You cannot approve your own."
              actions={<Button variant="subtle" size="xs" onClick={() => navigate('/commands')}>Open commands</Button>}>
              {mine.length === 0 ? (
                <EmptyState icon={IconTerminal2} title="No approvals waiting">When someone requests a lock or another sensitive action, it shows up here.</EmptyState>
              ) : (
                <Table highlightOnHover>
                  <Table.Tbody>
                    {mine.map((c) => (
                      <Table.Tr key={c.id} className="ds-row-link" onClick={() => navigate(`/commands/${c.id}`)}>
                        <Table.Td>
                          <Text size="sm" fw={600}>{label(c.type)} · {c.device_asset_id ?? c.device_id.slice(0, 8)}</Text>
                          <Text size="xs" c="dimmed" lineClamp={1}>{c.reason}</Text>
                        </Table.Td>
                        <Table.Td w={140} ta="right"><Text size="xs" c="dimmed">expires {formatIst(c.expires_at)}</Text></Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              )}
            </Section>
          )}

          {perms.has('device_read') && (
            <Section title="Silent for over 24 hours" description="These devices have not reported in. They may be switched off, offline, or the agent was removed."
              actions={<Button variant="subtle" size="xs" onClick={() => navigate('/devices?presence=offline')}>See all</Button>}>
              {offline.data?.items.length === 0 ? (
                <EmptyState icon={IconCircleCheck} title="Every device has reported in">No device has been silent for more than a day.</EmptyState>
              ) : (
                <Table highlightOnHover>
                  <Table.Tbody>
                    {offline.data?.items.map((d) => (
                      <Table.Tr key={d.id} className="ds-row-link" onClick={() => navigate(`/devices/${d.id}`)}>
                        <Table.Td><Text size="sm" fw={600}>{d.rentfoxxy_asset_id}</Text><Text size="xs" c="dimmed">{d.manufacturer} {d.model}</Text></Table.Td>
                        <Table.Td ta="right"><Text size="xs" c="dimmed">last seen {formatIst(d.last_seen_at)}</Text></Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              )}
            </Section>
          )}

          <Section title="Quick actions">
            <Stack gap="xs">
              {perms.has('device_read') && <QuickLink icon={IconDeviceLaptop} text="Find a device" hint="Search by asset ID, serial or model" to="/devices" />}
              {perms.has('qc_sign_off') && <QuickLink icon={IconChecklist} text="Set up a new device" hint="Install the agent and run the quality check" to="/enrollment" />}
              {perms.has('command_read') && <QuickLink icon={IconTerminal2} text="Commands and approvals" hint="See what was sent to devices and what is waiting" to="/commands" />}
              {f && f.open_overdue_case_refs > 0 && <QuickLink icon={IconPlugConnectedX} text={`${f.open_overdue_case_refs} overdue account${f.open_overdue_case_refs === 1 ? '' : 's'} from your CRM`} hint="Review before taking any action" to="/recovery" />}
              {perms.has('users_read') && <QuickLink icon={IconAlertTriangle} text="Users and roles" hint="Give colleagues the access they need" to="/users" />}
            </Stack>
          </Section>
        </SimpleGrid>
        {f && <Text size="xs" c="dimmed">Figures as of {formatIst(f.as_of)}. Updates every 30 seconds.</Text>}
        {!f && !perms.has('device_read') && <Status tone="info">Your role has no device access. Use the menu for the pages you can open.</Status>}
      </Stack>
    </>
  );
}

function QuickLink({ icon: I, text, hint, to }: { icon: typeof IconDeviceLaptop; text: string; hint: string; to: string }) {
  return (
    <Anchor component="button" onClick={() => navigate(to)} underline="never" c="inherit" ta="left">
      <Group gap="sm" wrap="nowrap" p="xs" style={{ borderRadius: 8, border: '1px solid var(--mantine-color-default-border)' }}>
        <I size={20} stroke={1.6} color="var(--mantine-color-ds-filled)" />
        <div><Text size="sm" fw={600}>{text}</Text><Text size="xs" c="dimmed">{hint}</Text></div>
      </Group>
    </Anchor>
  );
}
