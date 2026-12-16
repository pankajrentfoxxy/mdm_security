import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert, Anchor, Badge, Button, Code, Divider, Group, Image, Modal, NumberInput, Paper, PasswordInput, Select, Stack, Table, Text, TextInput,
  Textarea, Title, SimpleGrid, Box, ThemeIcon, SegmentedControl, Switch,
} from '@mantine/core';
import { IconBuildingSkyscraper, IconCheck } from '@tabler/icons-react';
import { api, type Schemas } from './api/client';
import { activeGrant, login, setBuiltInSession, ssoEnabled, switchTenant } from './auth';
import { ErrorBox } from './ErrorBox';
import { PageHeader } from './ui';
import { AlertChannels } from './Tracking';
import { StepUpHint } from './Commands';
import { formatIst } from './time';

/** Human labels for roles (ADR-0017). Platform roles exist only in the platform tenant. */
export const ROLE_LABELS: Record<Schemas['Role'], string> = {
  tenant_owner: 'Tenant Owner', tenant_admin: 'Tenant Admin', operations: 'Operations', finance: 'Finance', security_admin: 'Security Admin',
  security_approver: 'Security Approver', technician: 'Technician', auditor: 'Auditor', support: 'Support (read-only)',
  platform_owner: 'Platform Owner', platform_support: 'Platform Support', platform_compliance: 'Platform Compliance',
};
export const roleLabel = (r: string) => ROLE_LABELS[r as Schemas['Role']] ?? r.replaceAll('_', ' ');

const Reason = ({ value, onChange, label = 'Reason' }: { value: string; onChange: (v: string) => void; label?: string }) => (
  <Textarea label={label} description="At least 10 characters. Recorded in the audit log." value={value} onChange={(e) => onChange(e.currentTarget.value)} required />
);
const ok = (r: string) => r.trim().length >= 10;

/** Sign-in: company SSO (OIDC) or a built-in Devisafe Everywhere account (password + authenticator code). */
export function SignIn() {
  const [org, setOrg] = useState(localStorage.getItem('ds.org') ?? '');
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [code, setCode] = useState('');
  const submit = useMutation({
    mutationFn: async () => (await api.POST('/v1/auth/login', { body: { organisation: org.trim(), email: email.trim(), password, code: code.trim() } })).data!,
    onSuccess: (r) => {
      localStorage.setItem('ds.org', org.trim()); // organisation slug only, never credentials
      setBuiltInSession(r.access_token, r.expires_at);
      window.location.assign('/');
    },
  });
  return (
    <SimpleGrid cols={{ base: 1, md: 2 }} spacing={0} mih="100vh">
      <Box visibleFrom="md" p={56} style={{ background: 'linear-gradient(160deg, #0b2a30 0%, #00525a 100%)', color: 'white', display: 'flex', flexDirection: 'column', justifyContent: 'space-between' }}>
        <Image src="/devisafe-mark.svg" alt="" w={56} />
        <div>
          <Title order={1} fz={40} lh={1.15} c="white">Every device you own,<br />protected everywhere.</Title>
          <Text mt="md" fz="lg" c="rgba(255,255,255,0.8)" maw={460}>
            Know where each laptop stands, get alerted when something looks wrong, and lock or recover it under clear, two-person rules.
          </Text>
          <Stack gap="xs" mt="xl">
            {['Live health and hardware for every laptop', 'BitLocker and firmware passwords kept safe', 'Every action recorded and approved by a second person'].map((t) => (
              <Group key={t} gap="sm"><ThemeIcon radius="xl" size={24} color="rgba(255,255,255,0.15)"><IconCheck size={15} /></ThemeIcon><Text c="rgba(255,255,255,0.9)">{t}</Text></Group>
            ))}
          </Stack>
        </div>
        <Text size="xs" c="rgba(255,255,255,0.55)">Devices are managed only with the user's knowledge. Personal devices are never enrolled.</Text>
      </Box>
      <Stack justify="center" align="center" px="md" py={48} bg="var(--mantine-color-body)">
        <Stack w={400} maw="100%">
          <Image src="/devisafe-logo.svg" alt="Devisafe Everywhere" w={220} mb="md" darkHidden />
          <Image src="/devisafe-logo-dark.svg" alt="Devisafe Everywhere" w={220} mb="md" lightHidden />
          <Title order={2} fz={26}>Sign in</Title>
          <Text c="dimmed" size="sm" mt={-8}>{ssoEnabled ? 'Use your company account, or your Devisafe Everywhere account.' : 'Use your Devisafe Everywhere account.'}</Text>
          {ssoEnabled && <>
            <Button onClick={() => void login()} size="md" leftSection={<IconBuildingSkyscraper size={18} />}>Sign in with company SSO</Button>
            <Divider label="or with a Devisafe Everywhere account" />
          </>}
          <form onSubmit={(e) => { e.preventDefault(); submit.mutate(); }}>
            <Stack>
              <TextInput label="Organisation" description="Your organisation's short name, e.g. rentfoxxy" value={org} onChange={(e) => setOrg(e.currentTarget.value)} required autoComplete="organization" />
              <TextInput label="Email" type="email" value={email} onChange={(e) => setEmail(e.currentTarget.value)} required autoComplete="username" />
              <PasswordInput label="Password" value={password} onChange={(e) => setPassword(e.currentTarget.value)} required autoComplete="current-password" />
              <TextInput label="Authenticator code" description="6 digits from your authenticator app" inputMode="numeric" maxLength={6} value={code} onChange={(e) => setCode(e.currentTarget.value)} required autoComplete="one-time-code" />
              {submit.error && <ErrorBox error={submit.error} />}
              <Button type="submit" variant={ssoEnabled ? 'default' : 'filled'} loading={submit.isPending}>Sign in</Button>
            </Stack>
          </form>
          <Text size="xs" c="dimmed" ta="center">Multi-factor authentication is required for every account.</Text>
        </Stack>
      </Stack>
    </SimpleGrid>
  );
}

/** Account setup from an invitation link (/setup?token=…): choose a password, add the authenticator, confirm one code. */
export function Setup({ token }: { token: string }) {
  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [code, setCode] = useState('');
  const [done, setDone] = useState(false);
  const setup = useMutation({ mutationFn: async () => (await api.POST('/v1/auth/setup', { body: { setup_token: token, password } })).data! });
  const verify = useMutation({
    mutationFn: async () => { await api.POST('/v1/auth/setup/verify', { body: { setup_token: token, code: code.trim() } }); },
    onSuccess: () => setDone(true),
  });
  return (
    <Stack align="center" mt={80} px="md">
      <Image src="/devisafe-logo.svg" alt="Devisafe Everywhere" w={260} />
      <Paper p="xl" w={460} maw="100%">
        {done ? (
          <Stack>
            <Title order={3}>Your account is ready</Title>
            <Text>Sign in with your organisation, email, password and a code from your authenticator app.</Text>
            <Button component="a" href="/">Go to sign-in</Button>
          </Stack>
        ) : !setup.data ? (
          <Stack>
            <Title order={3}>Set up your account</Title>
            <PasswordInput label="New password" description="At least 12 characters." value={password} onChange={(e) => setPassword(e.currentTarget.value)} autoComplete="new-password" />
            <PasswordInput label="Confirm password" value={confirm} onChange={(e) => setConfirm(e.currentTarget.value)} error={confirm && confirm !== password ? 'Passwords do not match' : undefined} autoComplete="new-password" />
            {setup.error && <ErrorBox error={setup.error} />}
            <Button onClick={() => setup.mutate()} disabled={password.length < 12 || password !== confirm} loading={setup.isPending}>Continue</Button>
          </Stack>
        ) : (
          <Stack>
            <Title order={3}>Add your authenticator</Title>
            <Text size="sm">In your authenticator app (Microsoft Authenticator, Google Authenticator or similar), add an account with this key:</Text>
            <Code block>{setup.data.secret.match(/.{1,4}/g)?.join(' ')}</Code>
            <Anchor size="sm" href={setup.data.otpauth_uri}>Open in authenticator app on this device</Anchor>
            <TextInput label="Enter the 6-digit code it shows" inputMode="numeric" maxLength={6} value={code} onChange={(e) => setCode(e.currentTarget.value)} autoComplete="one-time-code" />
            {verify.error && <ErrorBox error={verify.error} />}
            <Button onClick={() => verify.mutate()} disabled={code.trim().length !== 6} loading={verify.isPending}>Confirm</Button>
          </Stack>
        )}
      </Paper>
    </Stack>
  );
}

/** Header control for platform users: platform console, or one tenant under an approved support grant (read-only, audited). */
export function TenantSwitcher({ me }: { me: Schemas['MeDto'] }) {
  const isPlatformUser = me.tenant?.is_platform || !!me.support_grant_id;
  const grants = useQuery({
    queryKey: ['my-grants'],
    enabled: isPlatformUser,
    queryFn: async () => (await api.GET('/v1/platform/support-grants')).data!,
  });
  if (!isPlatformUser) return me.tenant ? <Badge variant="light" size="lg">{me.tenant.display_name}</Badge> : null;
  const active = (grants.data ?? []).filter((g) => g.status === 'active');
  return (
    <Select
      aria-label="Organisation"
      size="xs"
      w={260}
      value={activeGrant() ?? 'platform'}
      onChange={(v) => switchTenant(v === 'platform' ? null : v)}
      data={[
        { value: 'platform', label: 'Platform console' },
        ...active.map((g) => ({ value: g.id, label: `${g.tenant_name ?? g.tenant_id} (support, until ${formatIst(g.expires_at)})` })),
      ]}
    />
  );
}

/** Shown on every page while acting under a support grant. */
export function SupportBanner({ me }: { me: Schemas['MeDto'] }) {
  if (!me.support_grant_id) return null;
  return (
    <Alert color="orange" title={`Support access to ${me.tenant?.display_name}`} mb="md">
      Read-only. Every page you open is recorded in {me.tenant?.display_name}'s audit log under this support grant.
      <Button size="xs" variant="white" ml="sm" onClick={() => switchTenant(null)}>Leave</Button>
    </Alert>
  );
}

/** Operator console: tenants (aggregates only), onboarding, suspension, BIOS-serial conflicts, support-grant requests. */
export function OperatorConsole({ perms }: { perms: Set<string> }) {
  const qc = useQueryClient();
  const tenants = useQuery({ queryKey: ['tenants'], queryFn: async () => (await api.GET('/v1/platform/tenants')).data! });
  const conflicts = useQuery({ queryKey: ['serial-conflicts'], queryFn: async () => (await api.GET('/v1/platform/serial-conflicts')).data! });
  const grants = useQuery({ queryKey: ['my-grants'], enabled: perms.has('platform_support_request'), queryFn: async () => (await api.GET('/v1/platform/support-grants')).data! });
  const [action, setAction] = useState<{ tenant: Schemas['TenantDto']; kind: 'suspend' | 'reactivate' | 'support' | 'owner' } | null>(null);
  const [creating, setCreating] = useState(false);
  const name = (id: string) => tenants.data?.find((t) => t.id === id)?.display_name ?? id;
  return (
    <Stack>
      <Group justify="space-between">
        <PageHeader title="Tenants" description="The organisations using Devisafe Everywhere. You cannot see or act on their devices without a time-limited support grant from them." />
        {perms.has('platform_tenants_manage') && <Button onClick={() => setCreating(true)}>Onboard tenant</Button>}
      </Group>
      <Text size="sm" c="dimmed">Counts come from an audited operator function. Tenant data itself needs a support grant the tenant approves.</Text>
      {tenants.error && <ErrorBox error={tenants.error} />}
      <Table highlightOnHover>
        <Table.Thead>
          <Table.Tr><Table.Th>Tenant</Table.Th><Table.Th>Slug</Table.Th><Table.Th>Plan</Table.Th><Table.Th>Devices</Table.Th><Table.Th>KYC</Table.Th><Table.Th>Status</Table.Th><Table.Th /></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {tenants.data?.filter((t) => !t.is_platform).map((t) => (
            <Table.Tr key={t.id}>
              <Table.Td>{t.display_name}<Text size="xs" c="dimmed">{t.legal_name}</Text></Table.Td>
              <Table.Td><Code>{t.slug}</Code></Table.Td>
              <Table.Td>{t.plan}</Table.Td>
              <Table.Td>{t.active_devices ?? 0} / {t.device_quota}</Table.Td>
              <Table.Td>{t.kyc_status}</Table.Td>
              <Table.Td><Badge color={t.status === 'active' ? 'ds' : 'orange'} variant="light">{t.status}</Badge>{t.suspended_reason && <Text size="xs">{t.suspended_reason}</Text>}</Table.Td>
              <Table.Td>
                <Group gap="xs" justify="flex-end">
                  {perms.has('platform_support_request') && <Button size="xs" variant="default" onClick={() => setAction({ tenant: t, kind: 'support' })}>Request support access</Button>}
                  {perms.has('platform_tenants_manage') && <Button size="xs" variant="default" onClick={() => setAction({ tenant: t, kind: 'owner' })}>Invite owner</Button>}
                  {perms.has('platform_tenants_manage') && t.status === 'active' && <Button size="xs" color="orange" variant="light" onClick={() => setAction({ tenant: t, kind: 'suspend' })}>Suspend</Button>}
                  {perms.has('platform_tenants_manage') && t.status === 'suspended' && <Button size="xs" variant="light" onClick={() => setAction({ tenant: t, kind: 'reactivate' })}>Reactivate</Button>}
                </Group>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>

      {grants.data && grants.data.length > 0 && (
        <>
          <Title order={4} mt="md">My support access requests</Title>
          <Table>
            <Table.Thead><Table.Tr><Table.Th>Tenant</Table.Th><Table.Th>Reason</Table.Th><Table.Th>Status</Table.Th><Table.Th>Expires (IST)</Table.Th><Table.Th /></Table.Tr></Table.Thead>
            <Table.Tbody>
              {grants.data.map((g) => (
                <Table.Tr key={g.id}>
                  <Table.Td>{g.tenant_name ?? name(g.tenant_id)}</Table.Td>
                  <Table.Td>{g.reason}</Table.Td>
                  <Table.Td><Badge variant="light">{g.status}</Badge></Table.Td>
                  <Table.Td>{formatIst(g.expires_at)}</Table.Td>
                  <Table.Td>{g.status === 'active' && <Button size="xs" onClick={() => switchTenant(g.id)}>Open (read-only)</Button>}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </>
      )}

      <Title order={4} mt="md">Same BIOS serial in more than one tenant</Title>
      <Text size="sm" c="dimmed">Flagged for review only: a device can legitimately move between vendors. No tenant learns about the other.</Text>
      {conflicts.error && <ErrorBox error={conflicts.error} />}
      {conflicts.data?.length === 0 && <Text size="sm">No conflicts.</Text>}
      {!!conflicts.data?.length && (
        <Table>
          <Table.Thead><Table.Tr><Table.Th>Serial</Table.Th><Table.Th>Tenants</Table.Th></Table.Tr></Table.Thead>
          <Table.Tbody>
            {conflicts.data.map((c) => (
              <Table.Tr key={c.serial_number}><Table.Td><Code>{c.serial_number}</Code></Table.Td><Table.Td>{c.tenant_ids.map(name).join(', ')}</Table.Td></Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}

      {creating && <CreateTenant onClose={() => { setCreating(false); void qc.invalidateQueries({ queryKey: ['tenants'] }); }} />}
      {action && <TenantAction {...action} onClose={() => { setAction(null); void qc.invalidateQueries(); }} />}
    </Stack>
  );
}

function CreateTenant({ onClose }: { onClose: () => void }) {
  const [f, setF] = useState({ slug: '', legal_name: '', display_name: '', registration_no: '', gstin: '', plan: 'protect', device_quota: 500, support_contact: '', reason: '', customer_type: 'vendor' });
  const set = (k: keyof typeof f) => (v: string | number) => setF({ ...f, [k]: v });
  const create = useMutation({
    mutationFn: async () => (await api.POST('/v1/platform/tenants', {
      body: { ...f, registration_no: f.registration_no || null, gstin: f.gstin || null, support_contact: f.support_contact || null },
    })).data!,
    onSuccess: onClose,
  });
  return (
    <Modal opened onClose={onClose} title="Onboard tenant" size="lg">
      <Stack>
        <Text size="sm">Creates the tenant with its own signing keys and device certificate authority. Invite its owner afterwards.</Text>
        <div>
          <Text size="sm" fw={500} mb={4}>Kind of customer</Text>
          <SegmentedControl fullWidth value={f.customer_type} onChange={set('customer_type')} data={[
            { value: 'vendor', label: 'Rents or leases laptops to others' },
            { value: 'business', label: 'Protects its own staff laptops' },
          ]} />
          <Text size="xs" c="dimmed" mt={4}>Only changes the wording in their console (customer and contract, or employee and assignment). Features are the same.</Text>
        </div>
        <Group grow>
          <TextInput label="Legal name" value={f.legal_name} onChange={(e) => set('legal_name')(e.currentTarget.value)} required />
          <TextInput label="Display name" value={f.display_name} onChange={(e) => set('display_name')(e.currentTarget.value)} required />
        </Group>
        <TextInput label="Slug" description="Lower-case letters, digits and dashes. Used at sign-in; cannot change." value={f.slug} onChange={(e) => set('slug')(e.currentTarget.value.toLowerCase())} required />
        <Group grow>
          <TextInput label="Registration no. (CIN)" value={f.registration_no} onChange={(e) => set('registration_no')(e.currentTarget.value)} />
          <TextInput label="GSTIN" value={f.gstin} onChange={(e) => set('gstin')(e.currentTarget.value)} />
        </Group>
        <Group grow>
          <Select label="Plan" data={[{ value: 'track', label: 'Track' }, { value: 'protect', label: 'Protect' }, { value: 'recover', label: 'Recover' }]} value={f.plan} onChange={(v) => set('plan')(v ?? 'protect')} />
          <NumberInput label="Device quota" min={1} value={f.device_quota} onChange={(v) => set('device_quota')(Number(v) || 1)} />
        </Group>
        <TextInput label="Support contact" placeholder="support@vendor.in · +91 …" value={f.support_contact} onChange={(e) => set('support_contact')(e.currentTarget.value)} />
        <Reason value={f.reason} onChange={set('reason')} />
        {create.error && <StepUpHint error={create.error} />}
        <Button onClick={() => create.mutate()} disabled={!ok(f.reason) || !f.slug || !f.legal_name || !f.display_name} loading={create.isPending}>Create tenant</Button>
      </Stack>
    </Modal>
  );
}

function TenantAction({ tenant, kind, onClose }: { tenant: Schemas['TenantDto']; kind: 'suspend' | 'reactivate' | 'support' | 'owner'; onClose: () => void }) {
  const [reason, setReason] = useState('');
  const [email, setEmail] = useState('');
  const [name, setName] = useState('');
  const run = useMutation({
    mutationFn: async () => {
      const p = { params: { path: { id: tenant.id } } };
      if (kind === 'suspend') return (await api.POST('/v1/platform/tenants/{id}/suspend', { ...p, body: { reason } })).data;
      if (kind === 'reactivate') return (await api.POST('/v1/platform/tenants/{id}/reactivate', { ...p, body: { reason } })).data;
      if (kind === 'support') return (await api.POST('/v1/platform/support-grants', { body: { target_tenant_id: tenant.id, reason } })).data;
      return (await api.POST('/v1/platform/tenants/{id}/owner-invitations', { ...p, body: { email, display_name: name, reason } })).data;
    },
    onSuccess: (r) => { if (kind !== 'owner') onClose(); else setInvite(r as Schemas['CreatedUserDto']); },
  });
  const [invite, setInvite] = useState<Schemas['CreatedUserDto'] | null>(null);
  const title = { suspend: 'Suspend', reactivate: 'Reactivate', support: 'Request support access to', owner: 'Invite owner of' }[kind];
  return (
    <Modal opened onClose={onClose} title={`${title} ${tenant.display_name}`}>
      {invite ? <InviteLink invite={invite} onClose={onClose} /> : (
        <Stack>
          {kind === 'suspend' && <Text size="sm">Users can still sign in and read. Changes, enrollment and new commands stop. Devices are not touched.</Text>}
          {kind === 'support' && <Text size="sm">{tenant.display_name}'s Tenant Admin must approve. Access is read-only, lasts 4 hours and every request is in their audit log.</Text>}
          {kind === 'owner' && (
            <>
              <TextInput label="Owner email" type="email" value={email} onChange={(e) => setEmail(e.currentTarget.value)} required />
              <TextInput label="Owner name" value={name} onChange={(e) => setName(e.currentTarget.value)} required />
            </>
          )}
          <Reason value={reason} onChange={setReason} />
          {run.error && <StepUpHint error={run.error} />}
          <Button onClick={() => run.mutate()} disabled={!ok(reason) || (kind === 'owner' && (!email || !name))} loading={run.isPending}
            color={kind === 'suspend' ? 'orange' : undefined}>{title.split(' ')[0]}</Button>
        </Stack>
      )}
    </Modal>
  );
}

/** One-time invitation link. Shown once; send it to the person through your usual channel. */
export function InviteLink({ invite, onClose }: { invite: Schemas['CreatedUserDto']; onClose: () => void }) {
  const link = `${window.location.origin}/setup?token=${encodeURIComponent(invite.setup_token)}`;
  return (
    <Stack>
      <Alert color="ds" title={`Invitation for ${invite.email}`}>
        Send this link to {invite.display_name}. It works once and expires {formatIst(invite.setup_expires_at)}. It is not shown again.
      </Alert>
      <Code block style={{ wordBreak: 'break-all' }}>{link}</Code>
      <Group justify="flex-end">
        <Button variant="default" onClick={() => void navigator.clipboard.writeText(link)}>Copy link</Button>
        <Button onClick={onClose}>Done</Button>
      </Group>
    </Stack>
  );
}

/** Tenant side of support access: approve (step-up, 4 h), reject or revoke. */
export function SupportAccess() {
  const qc = useQueryClient();
  const grants = useQuery({ queryKey: ['support-grants'], queryFn: async () => (await api.GET('/v1/support-grants')).data! });
  const [pick, setPick] = useState<{ g: Schemas['SupportGrantDto']; kind: 'approve' | 'reject' | 'revoke' } | null>(null);
  const [reason, setReason] = useState('');
  const run = useMutation({
    mutationFn: async () => {
      const p = { params: { path: { id: pick!.g.id } }, body: { reason } };
      if (pick!.kind === 'approve') return (await api.POST('/v1/support-grants/{id}/approve', p)).data;
      if (pick!.kind === 'reject') return (await api.POST('/v1/support-grants/{id}/reject', p)).data;
      return (await api.POST('/v1/support-grants/{id}/revoke', p)).data;
    },
    onSuccess: () => { setPick(null); setReason(''); void qc.invalidateQueries({ queryKey: ['support-grants'] }); },
  });
  return (
    <Stack>
      <PageHeader title="Support access" description="Let the Devisafe support team look at your account for a few hours, read-only. You approve each request and can end it at any time." />
      <Text size="sm" c="dimmed">Devisafe Everywhere staff can see your organisation only when you approve a request. Access is read-only, lasts 4 hours, and is recorded in your audit log.</Text>
      {grants.error && <ErrorBox error={grants.error} />}
      {grants.data?.length === 0 && <Text size="sm">No requests.</Text>}
      {!!grants.data?.length && (
        <Table highlightOnHover>
          <Table.Thead><Table.Tr><Table.Th>Requested by</Table.Th><Table.Th>Reason</Table.Th><Table.Th>Requested (IST)</Table.Th><Table.Th>Status</Table.Th><Table.Th>Expires (IST)</Table.Th><Table.Th /></Table.Tr></Table.Thead>
          <Table.Tbody>
            {grants.data.map((g) => (
              <Table.Tr key={g.id}>
                <Table.Td>{g.requested_by_email}</Table.Td>
                <Table.Td>{g.reason}</Table.Td>
                <Table.Td>{formatIst(g.requested_at)}</Table.Td>
                <Table.Td><Badge variant="light" color={g.status === 'active' ? 'orange' : 'gray'}>{g.status}</Badge></Table.Td>
                <Table.Td>{formatIst(g.expires_at)}</Table.Td>
                <Table.Td>
                  <Group gap="xs" justify="flex-end">
                    {g.status === 'pending' && <Button size="xs" onClick={() => setPick({ g, kind: 'approve' })}>Approve</Button>}
                    {g.status === 'pending' && <Button size="xs" variant="default" onClick={() => setPick({ g, kind: 'reject' })}>Reject</Button>}
                    {g.status === 'active' && <Button size="xs" color="orange" variant="light" onClick={() => setPick({ g, kind: 'revoke' })}>End access now</Button>}
                  </Group>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
      {pick && (
        <Modal opened onClose={() => setPick(null)} title={`${pick.kind === 'approve' ? 'Approve' : pick.kind === 'reject' ? 'Reject' : 'End'} support access for ${pick.g.requested_by_email}`}>
          <Stack>
            <Text size="sm">Their reason: {pick.g.reason}</Text>
            {pick.kind === 'approve' && <Text size="sm">They will be able to read (not change) your devices, commands and audit log for 4 hours.</Text>}
            <Reason value={reason} onChange={setReason} />
            {run.error && <StepUpHint error={run.error} />}
            <Button onClick={() => run.mutate()} disabled={!ok(reason)} loading={run.isPending}>Confirm</Button>
          </Stack>
        </Modal>
      )}
    </Stack>
  );
}

/** Organisation settings: name, support contact (shown to end customers), company SSO providers, user invitations. */
export function OrganisationSettings() {
  const qc = useQueryClient();
  const tenant = useQuery({ queryKey: ['tenant'], queryFn: async () => (await api.GET('/v1/tenant')).data! });
  const idps = useQuery({ queryKey: ['idps'], queryFn: async () => (await api.GET('/v1/tenant/identity-providers')).data! });
  const [edit, setEdit] = useState<{ display_name: string; support_contact: string; offline_alert_days: number; location_enabled: boolean; software_inventory_enabled: boolean; reason: string } | null>(null);
  const [idp, setIdp] = useState<{ issuer: string; audience: string; display_name: string; reason: string } | null>(null);
  const [invite, setInvite] = useState<{ email: string; display_name: string; reason: string } | null>(null);
  const [invited, setInvited] = useState<Schemas['CreatedUserDto'] | null>(null);
  const save = useMutation({
    mutationFn: async () => (await api.PUT('/v1/tenant', { body: { display_name: edit!.display_name, support_contact: edit!.support_contact || null, offline_alert_days: edit!.offline_alert_days,
      location_enabled: edit!.location_enabled, software_inventory_enabled: edit!.software_inventory_enabled, reason: edit!.reason } })).data,
    onSuccess: () => { setEdit(null); void qc.invalidateQueries({ queryKey: ['tenant'] }); void qc.invalidateQueries({ queryKey: ['me'] }); },
  });
  const addIdp = useMutation({
    mutationFn: async () => (await api.POST('/v1/tenant/identity-providers', { body: idp! })).data,
    onSuccess: () => { setIdp(null); void qc.invalidateQueries({ queryKey: ['idps'] }); },
  });
  const disableIdp = useMutation({
    mutationFn: async (id: string) => (await api.POST('/v1/tenant/identity-providers/{id}/disable', { params: { path: { id } }, body: { reason: 'disabled from organisation settings' } })).data,
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['idps'] }),
  });
  const sendInvite = useMutation({
    mutationFn: async () => (await api.POST('/v1/users', { body: invite! })).data!,
    onSuccess: (r) => { setInvite(null); setInvited(r); void qc.invalidateQueries({ queryKey: ['users'] }); },
  });
  const t = tenant.data;
  return (
    <Stack>
      <PageHeader title="Organisation" description="Your organisation's name, support contact shown on devices, sign-in options and alert settings." />
      {tenant.error && <ErrorBox error={tenant.error} />}
      {t && (
        <Paper p="lg">
          <Group justify="space-between" align="flex-start">
            <Stack gap={4}>
              <Text fw={700}>{t.display_name}</Text>
              <Text size="sm">{t.legal_name}{t.gstin && ` · GSTIN ${t.gstin}`}</Text>
              <Text size="sm">Sign-in name: <Code>{t.slug}</Code> · Plan: {t.plan} · Device quota: {t.device_quota}</Text>
              <Text size="sm">Support contact shown to your customers: {t.support_contact ?? <Text span c="orange.8">not set</Text>}</Text>
              <Text size="sm">Alert when a device has been offline for {t.offline_alert_days} days</Text>
              <Text size="sm">Location in Lost mode: {t.location_enabled ? 'on' : 'off'} · Software inventory: {t.software_inventory_enabled ? 'on' : 'off'}</Text>
            </Stack>
            <Button variant="default" onClick={() => setEdit({ display_name: t.display_name, support_contact: t.support_contact ?? '', offline_alert_days: t.offline_alert_days,
              location_enabled: t.location_enabled, software_inventory_enabled: t.software_inventory_enabled, reason: '' })}>Edit</Button>
          </Group>
        </Paper>
      )}

      <AlertChannels />

      <Group justify="space-between" mt="md">
        <Title order={4}>Company sign-in (SSO)</Title>
        <Button variant="default" onClick={() => setIdp({ issuer: '', audience: '', display_name: '', reason: '' })}>Add provider</Button>
      </Group>
      <Text size="sm" c="dimmed">OpenID Connect providers whose users may sign in to this organisation. Users still need a role here.</Text>
      {idps.error && <ErrorBox error={idps.error} />}
      {!!idps.data?.length && (
        <Table>
          <Table.Thead><Table.Tr><Table.Th>Name</Table.Th><Table.Th>Issuer</Table.Th><Table.Th>Audience</Table.Th><Table.Th>Status</Table.Th><Table.Th /></Table.Tr></Table.Thead>
          <Table.Tbody>
            {idps.data.map((p) => (
              <Table.Tr key={p.id}>
                <Table.Td>{p.display_name}</Table.Td><Table.Td><Code>{p.issuer}</Code></Table.Td><Table.Td><Code>{p.audience}</Code></Table.Td>
                <Table.Td><Badge variant="light" color={p.status === 'active' ? 'ds' : 'gray'}>{p.status}</Badge></Table.Td>
                <Table.Td>{p.status === 'active' && <Button size="xs" variant="subtle" color="orange" onClick={() => disableIdp.mutate(p.id)} loading={disableIdp.isPending}>Disable</Button>}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}

      <Group justify="space-between" mt="md">
        <Title order={4}>Devisafe Everywhere accounts</Title>
        <Button variant="default" onClick={() => setInvite({ email: '', display_name: '', reason: '' })}>Invite user</Button>
      </Group>
      <Text size="sm" c="dimmed">For people without company SSO. They set a password and an authenticator app; grant roles in Users and Roles.</Text>

      {edit && (
        <Modal opened onClose={() => setEdit(null)} title="Edit organisation">
          <Stack>
            <TextInput label="Display name" value={edit.display_name} onChange={(e) => setEdit({ ...edit, display_name: e.currentTarget.value })} />
            <TextInput label="Support contact" description="Shown on notices and the restricted sign-in screen." value={edit.support_contact} onChange={(e) => setEdit({ ...edit, support_contact: e.currentTarget.value })} />
            <NumberInput label="Offline alert after (days)" description="An alert is raised once per offline period. 1–90." min={1} max={90}
              value={edit.offline_alert_days} onChange={(v) => setEdit({ ...edit, offline_alert_days: Number(v) || 1 })} />
            <Switch label="Allow location in Lost mode" description="Only for laptops reported lost or stolen, with a banner on their screen, after a second person approves. Your contracts must tell customers about it. Turning this off ends every Lost mode."
              checked={edit.location_enabled} onChange={(e) => setEdit({ ...edit, location_enabled: e.currentTarget.checked })} />
            <Switch label="Collect the list of installed software" description="Programs installed for all users: name, version, publisher. Never usage. Only on laptops whose contract tells the customer about management. Turning this off deletes the lists."
              checked={edit.software_inventory_enabled} onChange={(e) => setEdit({ ...edit, software_inventory_enabled: e.currentTarget.checked })} />
            <Reason value={edit.reason} onChange={(v) => setEdit({ ...edit, reason: v })} />
            {save.error && <StepUpHint error={save.error} />}
            <Button onClick={() => save.mutate()} disabled={!ok(edit.reason) || !edit.display_name.trim()} loading={save.isPending}>Save</Button>
          </Stack>
        </Modal>
      )}
      {idp && (
        <Modal opened onClose={() => setIdp(null)} title="Add SSO provider">
          <Stack>
            <TextInput label="Name" placeholder="Microsoft Entra ID" value={idp.display_name} onChange={(e) => setIdp({ ...idp, display_name: e.currentTarget.value })} />
            <TextInput label="Issuer URL" placeholder="https://login.microsoftonline.com/<tenant-id>/v2.0" value={idp.issuer} onChange={(e) => setIdp({ ...idp, issuer: e.currentTarget.value })} />
            <TextInput label="Audience (client ID)" value={idp.audience} onChange={(e) => setIdp({ ...idp, audience: e.currentTarget.value })} />
            <Reason value={idp.reason} onChange={(v) => setIdp({ ...idp, reason: v })} />
            {addIdp.error && <StepUpHint error={addIdp.error} />}
            <Button onClick={() => addIdp.mutate()} disabled={!ok(idp.reason) || !idp.issuer.startsWith('https://') || !idp.audience || !idp.display_name} loading={addIdp.isPending}>Add</Button>
          </Stack>
        </Modal>
      )}
      {invite && (
        <Modal opened onClose={() => setInvite(null)} title="Invite user">
          <Stack>
            <TextInput label="Email" type="email" value={invite.email} onChange={(e) => setInvite({ ...invite, email: e.currentTarget.value })} />
            <TextInput label="Name" value={invite.display_name} onChange={(e) => setInvite({ ...invite, display_name: e.currentTarget.value })} />
            <Reason value={invite.reason} onChange={(v) => setInvite({ ...invite, reason: v })} />
            {sendInvite.error && <StepUpHint error={sendInvite.error} />}
            <Button onClick={() => sendInvite.mutate()} disabled={!ok(invite.reason) || !invite.email || !invite.display_name} loading={sendInvite.isPending}>Create invitation</Button>
          </Stack>
        </Modal>
      )}
      {invited && (
        <Modal opened onClose={() => setInvited(null)} title="Invitation created">
          <InviteLink invite={invited} onClose={() => setInvited(null)} />
        </Modal>
      )}
    </Stack>
  );
}
