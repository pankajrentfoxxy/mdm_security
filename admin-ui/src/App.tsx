import { useEffect, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import {
  ActionIcon, Alert, AppShell, Avatar, Badge, Burger, Group, Image, Loader, Menu, NavLink, ScrollArea, Stack, Table, Text, TextInput, Tooltip,
  UnstyledButton, useComputedColorScheme, useMantineColorScheme,
} from '@mantine/core';
import { useDisclosure } from '@mantine/hooks';
import {
  IconAdjustments, IconAlertTriangle, IconApps, IconBuildingSkyscraper, IconChartBar, IconChecklist, IconFileSearch, IconHome, IconKey, IconDeviceLaptop,
  IconLifebuoy, IconLogout, IconMoon, IconPlugConnected, IconRocket, IconSearch, IconShieldLock, IconSun, IconTerminal2, IconUsers,
  IconUserShield, IconBriefcase, type Icon,
} from '@tabler/icons-react';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { LockKillSwitch } from './VendorLock';
import { DeviceDetail, DeviceList, QcScreen } from './Devices';
import { CommandCenter, CommandDetail } from './Commands';
import { FleetOverview, PolicyManager } from './Fleet';
import { accessToken, logout } from './auth';
import { formatIst } from './time';
import { RecoveryCases } from './Recovery';
import { AgentReleases, Alerts } from './Protection';
import { ErpSync } from './Erp';
import { AuditExport, UserActions, BreakGlassPanel } from './Admin';
import { OperatorConsole, OrganisationSettings, roleLabel, Setup, SignIn, SupportAccess, SupportBanner, TenantSwitcher } from './Tenancy';
import { Home } from './Home';
import { SoftwarePage } from './Tracking';
import { navigate, useRoute } from './router';
import { EmptyState, PageHeader, Status } from './ui';

type NavItem = { path: string; label: string; icon: Icon; perm: string; match?: (p: string) => boolean };
type NavGroup = { title?: string; items: NavItem[] };

// Grouped by the job people come to do. Each item appears only if the signed-in role can use it.
const NAV: NavGroup[] = [
  { items: [
    { path: '/', label: 'Home', icon: IconHome, perm: '', match: (p) => p === '/' },
    { path: '/fleet', label: 'Fleet overview', icon: IconChartBar, perm: 'fleet_read' },
  ] },
  { title: 'Devices', items: [
    { path: '/devices', label: 'All devices', icon: IconDeviceLaptop, perm: 'device_read' },
    { path: '/enrollment', label: 'Set up new devices', icon: IconChecklist, perm: 'qc_sign_off' },
    { path: '/software', label: 'Software', icon: IconApps, perm: 'device_read' },
    { path: '/alerts', label: 'Alerts', icon: IconAlertTriangle, perm: 'security_event_read' },
  ] },
  { title: 'Actions', items: [
    { path: '/commands', label: 'Commands and approvals', icon: IconTerminal2, perm: 'command_read' },
    { path: '/recovery', label: 'Recovery cases', icon: IconLifebuoy, perm: 'recovery_read' },
  ] },
  { title: 'Settings', items: [
    { path: '/policies', label: 'Policies and notices', icon: IconAdjustments, perm: 'policy_read' },
    { path: '/users', label: 'Users and roles', icon: IconUsers, perm: 'users_read' },
    { path: '/integrations', label: 'CRM / ERP sync', icon: IconPlugConnected, perm: 'erp_sync_read' },
    { path: '/support-access', label: 'Support access', icon: IconUserShield, perm: 'support_grant_approve' },
    { path: '/organisation', label: 'Organisation', icon: IconBriefcase, perm: 'system_config' },
    { path: '/audit', label: 'Audit log', icon: IconFileSearch, perm: 'audit_read' },
  ] },
  { title: 'Platform', items: [
    { path: '/platform/tenants', label: 'Tenants', icon: IconBuildingSkyscraper, perm: 'platform_tenants_read' },
    { path: '/platform/releases', label: 'Agent releases', icon: IconRocket, perm: 'platform_releases_manage' },
    { path: '/platform/kill-switch', label: 'Lock kill switch', icon: IconShieldLock, perm: 'platform_lock_kill_switch' },
  ] },
];

export function App() {
  const [signedIn, setSignedIn] = useState<boolean | null>(null);
  useEffect(() => void accessToken().then((t) => setSignedIn(!!t)), []);
  const me = useQuery({ queryKey: ['me'], enabled: !!signedIn, queryFn: async () => (await api.GET('/v1/me')).data! });

  const setupToken = window.location.pathname === '/setup' ? new URLSearchParams(window.location.search).get('token') : null;
  if (setupToken) return <Setup token={setupToken} />;
  if (signedIn === null) return <Loader m="xl" />;
  if (!signedIn) return <SignIn />;
  if (me.error) return <Stack p="xl"><ErrorBox error={me.error} /></Stack>;
  if (!me.data) return <Loader m="xl" />;
  return <Shell me={me.data} />;
}

function Shell({ me }: { me: Schemas['MeDto'] }) {
  const [opened, { toggle, close }] = useDisclosure();
  const { path, parts } = useRoute();
  const perms = new Set(me.permissions);
  const go = (p: string) => { navigate(p); close(); };

  return (
    <AppShell header={{ height: 64 }} navbar={{ width: 260, breakpoint: 'sm', collapsed: { mobile: !opened } }} padding="xl"
      styles={{ main: { background: 'var(--ds-app-bg)' }, navbar: { background: 'var(--ds-nav-bg)' }, header: { background: 'var(--ds-nav-bg)' } }}>
      <AppShell.Header>
        <Group h="100%" px="lg" justify="space-between" wrap="nowrap">
          <Group gap="md" wrap="nowrap">
            <Burger opened={opened} onClick={toggle} hiddenFrom="sm" size="sm" aria-label="Menu" />
            <UnstyledButton onClick={() => go('/')} aria-label="Devisafe Everywhere home">
              <Image src="/devisafe-logo.svg" alt="Devisafe Everywhere" h={34} w="auto" darkHidden />
              <Image src="/devisafe-logo-dark.svg" alt="Devisafe Everywhere" h={34} w="auto" lightHidden />
            </UnstyledButton>
            <TenantSwitcher me={me} />
          </Group>
          <Group gap="sm" wrap="nowrap">
            {perms.has('device_read') && <DeviceSearch />}
            <ColorSchemeToggle />
            <UserMenu me={me} />
          </Group>
        </Group>
      </AppShell.Header>

      <AppShell.Navbar p="sm">
        <ScrollArea>
          {NAV.map((g, gi) => {
            const items = g.items.filter((i) => !i.perm || perms.has(i.perm));
            if (items.length === 0) return null;
            return (
              <Stack key={gi} gap={2} mb="md">
                {g.title && <Text size="xs" fw={700} c="dimmed" tt="uppercase" px="sm" mb={4} className="ds-nav-section">{g.title}</Text>}
                {items.map((i) => {
                  const active = i.match ? i.match(path) : path === i.path || path.startsWith(i.path + '/');
                  return (
                    <NavLink key={i.path} label={i.label} active={active} onClick={() => go(i.path)} variant="light"
                      leftSection={<i.icon size={19} stroke={1.7} />} style={{ borderRadius: 8 }} fw={active ? 600 : 500} />
                  );
                })}
              </Stack>
            );
          })}
        </ScrollArea>
      </AppShell.Navbar>

      <AppShell.Main>
        <SupportBanner me={me} />
        <Page me={me} perms={perms} parts={parts} />
      </AppShell.Main>
    </AppShell>
  );
}

function Page({ me, perms, parts }: { me: Schemas['MeDto']; perms: Set<string>; parts: string[] }) {
  const openDevice = (id: string) => navigate(`/devices/${id}`);
  const need = (perm: string, el: ReactNode) => (perms.has(perm) ? el : <NoAccess />);
  const [a, b, c] = parts;
  switch (a) {
    case undefined: return <Home me={me} perms={perms} />;
    case 'fleet': return need('fleet_read', <FleetOverview canReadDevices={perms.has('device_read')} />);
    case 'devices':
      if (!b) return need('device_read', <DeviceList me={me} canRegister={perms.has('device_register')} onOpen={openDevice} />);
      return need('device_read', <DeviceDetail id={b} tab={c} me={me} perms={perms} onBack={() => navigate('/devices')} />);
    case 'enrollment': return need('qc_sign_off', <QcScreen canCreateToken={perms.has('enrollment_token_create')} />);
    case 'software': return need('device_read', <SoftwarePage />);
    case 'alerts': return need('security_event_read', <Alerts perms={perms} onOpenDevice={openDevice} />);
    case 'commands':
      if (!b) return need('command_read', <CommandCenter onOpen={(id) => navigate(`/commands/${id}`)} />);
      return need('command_read', <CommandDetail id={b} me={me} perms={perms} onBack={() => navigate('/commands')} />);
    case 'recovery': return need('recovery_read', <RecoveryCases perms={perms} onOpenDevice={openDevice} />);
    case 'policies': return need('policy_read', <PolicyManager me={me} perms={perms} />);
    case 'users': return need('users_read', <Users me={me} perms={perms} />);
    case 'integrations': return need('erp_sync_read', <ErpSync perms={perms} />);
    case 'support-access': return need('support_grant_approve', <SupportAccess />);
    case 'organisation': return need('system_config', <OrganisationSettings />);
    case 'audit': return need('audit_read', <AuditExplorer canExport={perms.has('audit_export')} />);
    case 'platform':
      if (b === 'tenants') return need('platform_tenants_read', <OperatorConsole perms={perms} />);
      if (b === 'releases') return need('platform_releases_manage', <AgentReleases />);
      if (b === 'kill-switch') return need('platform_lock_kill_switch', <LockKillSwitch />);
      return <NotFound />;
    default: return <NotFound />;
  }
}

function NoAccess() {
  return <EmptyState icon={IconKey} title="Your role cannot open this page">Ask your organisation's admin for the role you need. Every role change is recorded in the audit log.</EmptyState>;
}

function NotFound() {
  return <EmptyState icon={IconSearch} title="Page not found">The link may be old. Use the menu on the left.</EmptyState>;
}

/** Jump to a device by asset ID, serial or model from anywhere. */
function DeviceSearch() {
  const [q, setQ] = useState('');
  return (
    <form onSubmit={(e) => { e.preventDefault(); if (q.trim()) navigate(`/devices?q=${encodeURIComponent(q.trim())}`); setQ(''); }} role="search">
      <TextInput placeholder="Find a device (asset ID, serial, model)" value={q} onChange={(e) => setQ(e.currentTarget.value)} w={300} visibleFrom="md"
        leftSection={<IconSearch size={16} />} aria-label="Find a device" radius="xl" />
    </form>
  );
}

function ColorSchemeToggle() {
  const { setColorScheme } = useMantineColorScheme();
  const scheme = useComputedColorScheme('light');
  const next = scheme === 'dark' ? 'light' : 'dark';
  return (
    <Tooltip label={`Switch to ${next} mode`}>
      <ActionIcon variant="default" size="lg" radius="xl" onClick={() => setColorScheme(next)} aria-label={`Switch to ${next} mode`}>
        {scheme === 'dark' ? <IconSun size={18} /> : <IconMoon size={18} />}
      </ActionIcon>
    </Tooltip>
  );
}

function UserMenu({ me }: { me: Schemas['MeDto'] }) {
  const initials = me.display_name.split(/[\s@.-]+/).filter(Boolean).slice(0, 2).map((s) => s[0]!.toUpperCase()).join('');
  return (
    <Menu position="bottom-end" width={260} shadow="md">
      <Menu.Target>
        <UnstyledButton aria-label="Your account">
          <Group gap="xs" wrap="nowrap">
            <Avatar color="ds" radius="xl" size={34}>{initials}</Avatar>
            <Text size="sm" fw={600} visibleFrom="lg">{me.display_name}</Text>
          </Group>
        </UnstyledButton>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>{me.email || me.display_name}</Menu.Label>
        <Group gap={4} px="sm" pb="xs">{me.roles.map((r) => <Badge key={r} size="sm">{roleLabel(r)}</Badge>)}</Group>
        <Menu.Divider />
        <Menu.Item leftSection={<IconLogout size={16} />} onClick={() => void logout()}>Sign out</Menu.Item>
      </Menu.Dropdown>
    </Menu>
  );
}

function AuditExplorer({ canExport }: { canExport: boolean }) {
  const [action, setAction] = useState('');
  const [targetId, setTargetId] = useState('');
  const events = useQuery({
    queryKey: ['audit', action, targetId],
    queryFn: async () =>
      (await api.GET('/v1/audit-events', { params: { query: { action: action || undefined, target_id: targetId || undefined, limit: 100 } } })).data!,
  });
  const chain = useQuery({ queryKey: ['chain'], queryFn: async () => (await api.GET('/v1/audit-events/chain-status')).data! });

  return (
    <>
      <PageHeader title="Audit log" description="Every action anyone took, who did it and why. Entries can never be edited or deleted; a hash chain proves nothing was changed."
        actions={canExport && <AuditExport action={action} targetId={targetId} />} />
      <Stack>
        {chain.data && (
          <Alert color={chain.data.verified ? 'green' : 'red'} title={chain.data.verified ? 'Log intact: nothing has been altered' : 'Log check failed'}>
            {chain.data.event_count.toLocaleString('en-IN')} entries checked at {formatIst(chain.data.verified_at)}
            {!chain.data.verified && ` — first broken link at entry ${chain.data.first_broken_seq} (${chain.data.problem})`}
          </Alert>
        )}
        <Group>
          <TextInput label="Action" placeholder="e.g. role.granted" value={action} onChange={(e) => setAction(e.currentTarget.value)} />
          <TextInput label="Target ID" placeholder="device, user or command id" value={targetId} onChange={(e) => setTargetId(e.currentTarget.value)} w={320} />
        </Group>
        {events.error && <ErrorBox error={events.error} />}
        <Table.ScrollContainer minWidth={900}>
          <Table highlightOnHover bg="var(--mantine-color-body)">
            <Table.Thead>
              <Table.Tr><Table.Th>#</Table.Th><Table.Th>When (IST)</Table.Th><Table.Th>Who</Table.Th><Table.Th>Action</Table.Th><Table.Th>Target</Table.Th><Table.Th>Reason</Table.Th></Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {events.data?.items.map((e) => (
                <Table.Tr key={e.id}>
                  <Table.Td c="dimmed">{e.seq}</Table.Td>
                  <Table.Td style={{ whiteSpace: 'nowrap' }}>{formatIst(e.occurred_at)}</Table.Td>
                  <Table.Td><Text size="sm">{e.actor_type}</Text><Text size="xs" c="dimmed" className="ds-mono">{e.actor_id.slice(0, 18)}</Text>
                    {e.break_glass && <Status tone="bad" size="sm">break-glass</Status>}</Table.Td>
                  <Table.Td><Text size="sm" fw={600}>{e.action}</Text></Table.Td>
                  <Table.Td><Text size="xs" c="dimmed">{e.target_type}</Text><Text size="xs" className="ds-mono">{e.target_id?.slice(0, 18)}</Text></Table.Td>
                  <Table.Td><Text size="sm" lineClamp={2}>{e.reason}</Text></Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      </Stack>
    </>
  );
}

function Users({ me, perms }: { me: Schemas['MeDto']; perms: Set<string> }) {
  const users = useQuery({ queryKey: ['users'], queryFn: async () => (await api.GET('/v1/users')).data! });
  return (
    <>
      <PageHeader title="Users and roles" description="Who can sign in and what each person is allowed to do. Risky actions always need a second person." />
      <Stack>
        {users.error && <ErrorBox error={users.error} />}
        <Table.ScrollContainer minWidth={800}>
          <Table highlightOnHover bg="var(--mantine-color-body)">
            <Table.Thead>
              <Table.Tr><Table.Th>Name</Table.Th><Table.Th>Status</Table.Th><Table.Th>Roles</Table.Th><Table.Th>Last sign-in (IST)</Table.Th><Table.Th /></Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {users.data?.items.map((u) => (
                <Table.Tr key={u.id}>
                  <Table.Td>
                    <Group gap="sm" wrap="nowrap">
                      <Avatar radius="xl" size={32} color="ds">{(u.display_name || u.email || '?')[0]!.toUpperCase()}</Avatar>
                      <div>
                        <Text size="sm" fw={600}>{u.display_name}{u.is_break_glass && <Status tone="bad" size="sm">break-glass</Status>}</Text>
                        <Text size="xs" c="dimmed">{u.email}</Text>
                      </div>
                    </Group>
                  </Table.Td>
                  <Table.Td><Status tone={u.status === 'active' ? 'good' : 'neutral'} size="sm">{u.status}</Status></Table.Td>
                  <Table.Td>
                    <Group gap={4}>
                      {u.roles.filter((r) => !r.revoked_at).map((r) => (
                        <Badge key={r.id}>{roleLabel(r.role)}{r.expires_at && ` until ${formatIst(r.expires_at)}`}</Badge>
                      ))}
                      {u.roles.filter((r) => !r.revoked_at).length === 0 && <Text size="xs" c="dimmed">No role yet</Text>}
                    </Group>
                  </Table.Td>
                  <Table.Td>{formatIst(u.last_auth_at)}</Table.Td>
                  <Table.Td>{perms.has('roles_manage') && u.id !== me.id && <UserActions user={u} />}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
        {perms.has('roles_manage') && <BreakGlassPanel me={me} users={users.data?.items ?? []} />}
      </Stack>
    </>
  );
}
