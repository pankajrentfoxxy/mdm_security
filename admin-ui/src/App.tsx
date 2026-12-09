import { useEffect, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Alert, AppShell, Badge, Button, Group, Image, Loader, NavLink, Stack, Table, Text, TextInput, Title } from '@mantine/core';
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

type Page = 'home' | 'fleet' | 'devices' | 'commands' | 'alerts' | 'policies' | 'qc' | 'recovery' | 'erp' | 'audit' | 'users' | 'tenants' | 'releases' | 'support' | 'org' | 'killswitch';

export function App() {
  const [signedIn, setSignedIn] = useState<boolean | null>(null);
  const [page, setPage] = useState<Page>('home');
  const [deviceId, setDeviceId] = useState<string | null>(null);
  const [commandId, setCommandId] = useState<string | null>(null);
  useEffect(() => void accessToken().then((t) => setSignedIn(!!t)), []);

  const me = useQuery({
    queryKey: ['me'],
    enabled: !!signedIn,
    queryFn: async () => (await api.GET('/v1/me')).data!,
  });

  const setupToken = window.location.pathname === '/setup' ? new URLSearchParams(window.location.search).get('token') : null;
  if (setupToken) return <Setup token={setupToken} />;
  if (signedIn === null) return <Loader m="xl" />;
  if (!signedIn) return <SignIn />;

  const perms = new Set(me.data?.permissions ?? []);
  return (
    <AppShell header={{ height: 56 }} navbar={{ width: 220, breakpoint: 'sm' }} padding="md">
      <AppShell.Header>
        <Group h="100%" px="md" justify="space-between">
          <Group gap="sm">
            <Image src="/devisafe-logo.svg" alt="Devisafe Everywhere" h={30} w="auto" />
            {me.data && <TenantSwitcher me={me.data} />}
          </Group>
          <Group>
            {me.data && <Text size="sm">{me.data.display_name}</Text>}
            <Button variant="subtle" size="xs" onClick={() => void logout()}>Sign out</Button>
          </Group>
        </Group>
      </AppShell.Header>
      <AppShell.Navbar p="xs" component="nav" aria-label="Main">
        <NavLink label="Home" active={page === 'home'} onClick={() => setPage('home')} />
        {perms.has('fleet_read') && <NavLink label="Fleet Overview" active={page === 'fleet'} onClick={() => setPage('fleet')} />}
        {perms.has('device_read') && <NavLink label="Devices" active={page === 'devices'} onClick={() => { setPage('devices'); setDeviceId(null); }} />}
        {perms.has('command_read') && <NavLink label="Command Center" active={page === 'commands'} onClick={() => { setPage('commands'); setCommandId(null); }} />}
        {perms.has('security_event_read') && <NavLink label="Alerts" active={page === 'alerts'} onClick={() => setPage('alerts')} />}
        {perms.has('policy_read') && <NavLink label="Policy Manager" active={page === 'policies'} onClick={() => setPage('policies')} />}
        {perms.has('qc_sign_off') && <NavLink label="Enrollment and QC" active={page === 'qc'} onClick={() => setPage('qc')} />}
        {perms.has('recovery_read') && <NavLink label="Recovery Cases" active={page === 'recovery'} onClick={() => setPage('recovery')} />}
        {perms.has('erp_sync_read') && <NavLink label="ERP Sync" active={page === 'erp'} onClick={() => setPage('erp')} />}
        {perms.has('audit_read') && <NavLink label="Audit Explorer" active={page === 'audit'} onClick={() => setPage('audit')} />}
        {perms.has('users_read') && <NavLink label="Users and Roles" active={page === 'users'} onClick={() => setPage('users')} />}
        {perms.has('support_grant_approve') && <NavLink label="Support access" active={page === 'support'} onClick={() => setPage('support')} />}
        {perms.has('system_config') && <NavLink label="Organisation" active={page === 'org'} onClick={() => setPage('org')} />}
        {perms.has('platform_tenants_read') && <NavLink label="Tenants" active={page === 'tenants'} onClick={() => setPage('tenants')} />}
        {perms.has('platform_releases_manage') && <NavLink label="Agent releases" active={page === 'releases'} onClick={() => setPage('releases')} />}
        {perms.has('platform_lock_kill_switch') && <NavLink label="Lock kill switch" active={page === 'killswitch'} onClick={() => setPage('killswitch')} />}
      </AppShell.Navbar>
      <AppShell.Main>
        {me.isLoading && <Loader />}
        {me.error && <ErrorBox error={me.error} />}
        {me.data && <SupportBanner me={me.data} />}
        {me.data && page === 'home' && <Home me={me.data} />}
        {me.data && page === 'tenants' && <OperatorConsole perms={perms} />}
        {me.data && page === 'support' && <SupportAccess />}
        {me.data && page === 'org' && <OrganisationSettings />}
        {me.data && page === 'devices' && !deviceId && <DeviceList canRegister={perms.has('device_register')} onOpen={setDeviceId} />}
        {me.data && page === 'fleet' && <FleetOverview />}
        {me.data && page === 'alerts' && <Alerts perms={perms} onOpenDevice={(id) => { setDeviceId(id); setPage('devices'); }} />}
        {me.data && page === 'releases' && <AgentReleases />}
        {me.data && page === 'killswitch' && <LockKillSwitch />}
        {me.data && page === 'devices' && deviceId && <DeviceDetail id={deviceId} perms={perms} onBack={() => setDeviceId(null)} />}
        {me.data && page === 'commands' && !commandId && <CommandCenter onOpen={setCommandId} />}
        {me.data && page === 'commands' && commandId && <CommandDetail id={commandId} me={me.data} perms={perms} onBack={() => setCommandId(null)} />}
        {me.data && page === 'policies' && <PolicyManager me={me.data} perms={perms} />}
        {me.data && page === 'qc' && <QcScreen canCreateToken={perms.has('enrollment_token_create')} />}
        {me.data && page === 'recovery' && <RecoveryCases perms={perms} onOpenDevice={(id) => { setDeviceId(id); setPage('devices'); }} />}
        {me.data && page === 'erp' && <ErpSync perms={perms} />}
        {me.data && page === 'audit' && <AuditExplorer canExport={perms.has('audit_export')} />}
        {me.data && page === 'users' && <Users me={me.data} perms={perms} />}
      </AppShell.Main>
    </AppShell>
  );
}

function Home({ me }: { me: Schemas['MeDto'] }) {
  return (
    <Stack>
      <Title order={3}>Signed in as {me.display_name}</Title>
      {me.tenant && <Text>{me.tenant.is_platform ? 'Devisafe Everywhere platform' : me.tenant.display_name}</Text>}
      <Text size="sm" c="dimmed">Data as of {formatIst(me.as_of)}</Text>
      <Group>{me.roles.map((r) => <Badge key={r}>{roleLabel(r)}</Badge>)}</Group>
    </Stack>
  );
}

function AuditExplorer({ canExport }: { canExport: boolean }) {
  const [action, setAction] = useState('');
  const [targetId, setTargetId] = useState('');
  const events = useQuery({
    queryKey: ['audit', action, targetId],
    queryFn: async () =>
      (await api.GET('/v1/audit-events', {
        params: { query: { action: action || undefined, target_id: targetId || undefined, limit: 100 } },
      })).data!,
  });
  const chain = useQuery({ queryKey: ['chain'], queryFn: async () => (await api.GET('/v1/audit-events/chain-status')).data! });

  return (
    <Stack>
      <Title order={3}>Audit Explorer</Title>
      {chain.data && (
        <Alert color={chain.data.verified ? 'green' : 'red'} title={chain.data.verified ? 'Hash chain verified' : 'Hash chain verification failed'}>
          {chain.data.event_count} events checked at {formatIst(chain.data.verified_at)}
          {!chain.data.verified && ` — first broken link at seq ${chain.data.first_broken_seq} (${chain.data.problem})`}
        </Alert>
      )}
      <Group>
        <TextInput label="Action" placeholder="e.g. role.granted" value={action} onChange={(e) => setAction(e.currentTarget.value)} />
        <TextInput label="Target ID" value={targetId} onChange={(e) => setTargetId(e.currentTarget.value)} />
        {canExport && <AuditExport action={action} targetId={targetId} />}
      </Group>
      {events.error && <ErrorBox error={events.error} />}
      <Table striped>
        <Table.Thead>
          <Table.Tr><Table.Th>Seq</Table.Th><Table.Th>When (IST)</Table.Th><Table.Th>Actor</Table.Th><Table.Th>Action</Table.Th><Table.Th>Target</Table.Th><Table.Th>Reason</Table.Th></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {events.data?.items.map((e) => (
            <Table.Tr key={e.id}>
              <Table.Td>{e.seq}</Table.Td>
              <Table.Td>{formatIst(e.occurred_at)}</Table.Td>
              <Table.Td>{e.actor_type}:{e.actor_id}{e.break_glass && <Badge color="red" ml="xs">break-glass</Badge>}</Table.Td>
              <Table.Td>{e.action}</Table.Td>
              <Table.Td>{e.target_type}:{e.target_id}</Table.Td>
              <Table.Td>{e.reason}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Stack>
  );
}

function Users({ me, perms }: { me: Schemas['MeDto']; perms: Set<string> }) {
  const users = useQuery({ queryKey: ['users'], queryFn: async () => (await api.GET('/v1/users')).data! });
  return (
    <Stack>
      <Title order={3}>Users and Roles</Title>
      {users.error && <ErrorBox error={users.error} />}
      <Table striped>
        <Table.Thead>
          <Table.Tr><Table.Th>Name</Table.Th><Table.Th>Email</Table.Th><Table.Th>Status</Table.Th><Table.Th>Roles</Table.Th><Table.Th>Last sign-in (IST)</Table.Th><Table.Th /></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {users.data?.items.map((u) => (
            <Table.Tr key={u.id}>
              <Table.Td>{u.display_name}{u.is_break_glass && <Badge color="red" ml="xs">break-glass</Badge>}</Table.Td>
              <Table.Td>{u.email}</Table.Td>
              <Table.Td>{u.status}</Table.Td>
              <Table.Td>
                <Group gap={4}>
                  {u.roles.filter((r) => !r.revoked_at).map((r) => (
                    <Badge key={r.id} variant="light">{roleLabel(r.role)}{r.expires_at && ` until ${formatIst(r.expires_at)}`}</Badge>
                  ))}
                </Group>
              </Table.Td>
              <Table.Td>{formatIst(u.last_auth_at)}</Table.Td>
              <Table.Td>{perms.has('roles_manage') && u.id !== me.id && <UserActions user={u} />}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {perms.has('roles_manage') && <BreakGlassPanel me={me} users={users.data?.items ?? []} />}
    </Stack>
  );
}
