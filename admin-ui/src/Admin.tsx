import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Alert, Badge, Button, Group, Menu, Modal, MultiSelect, Paper, Select, Stack, Table, Text, Textarea, Title } from '@mantine/core';
import { api, ApiError, type Schemas } from './api/client';
import { accessToken } from './auth';
import { ErrorBox } from './ErrorBox';
import { StepUpHint } from './Commands';
import { formatIst } from './time';
import { roleLabel } from './Tenancy';

type Role = Schemas['Role'];
// Tenant roles only: platform roles are granted in the platform tenant, Support only through a support grant.
const ROLES: Role[] = ['auditor', 'technician', 'operations', 'finance', 'security_admin', 'security_approver', 'tenant_admin', 'tenant_owner'];

/** Export the current filter as CSV/JSON. Step-up and a reason; the export is itself recorded in the audit log. */
export function AuditExport({ action, targetId }: { action: string; targetId: string }) {
  const [open, setOpen] = useState(false);
  const [format, setFormat] = useState('csv');
  const [reason, setReason] = useState('');
  const run = useMutation({
    mutationFn: async () => {
      // A file download, not JSON: plain fetch with the same bearer token as the typed client.
      const q = new URLSearchParams({ format, reason });
      if (action) q.set('action', action);
      if (targetId) q.set('target_id', targetId);
      const token = await accessToken();
      const res = await fetch(`/v1/audit-events/export?${q}`, { headers: token ? { Authorization: `Bearer ${token}` } : {} });
      if (!res.ok) {
        const b = await res.json().catch(() => ({}) as Record<string, unknown>);
        throw new ApiError(res.status, String(b.code ?? 'error'), (b.correlation_id as string) ?? null, b.detail as string | undefined);
      }
      const url = URL.createObjectURL(await res.blob());
      const a = document.createElement('a');
      a.href = url;
      a.download = `rdc-audit-${new Date().toISOString().slice(0, 19).replaceAll(':', '')}.${format}`;
      a.click();
      URL.revokeObjectURL(url);
    },
    onSuccess: () => { setOpen(false); setReason(''); },
  });
  return (
    <>
      <Button variant="default" mt="lg" onClick={() => setOpen(true)}>Export…</Button>
      <Modal opened={open} onClose={() => setOpen(false)} title="Export audit events">
        <Stack>
          <Text size="sm">Exports the events matching the current filters (up to 50,000). The export, its filters and a checksum are recorded in the audit log.</Text>
          <Select label="Format" data={[{ value: 'csv', label: 'CSV' }, { value: 'json', label: 'JSON' }]} value={format} onChange={(v) => setFormat(v ?? 'csv')} />
          <Textarea label="Reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} required />
          {run.error && <StepUpHint error={run.error} />}
          <Button onClick={() => run.mutate()} disabled={reason.trim().length < 10} loading={run.isPending}>Export</Button>
        </Stack>
      </Modal>
    </>
  );
}

/** Grant / revoke a role or change status for one user. Every change needs a reason and a fresh MFA sign-in. */
export function UserActions({ user }: { user: Schemas['UserDto'] }) {
  const qc = useQueryClient();
  const [mode, setMode] = useState<'grant' | 'revoke' | 'status' | null>(null);
  const [role, setRole] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const active = user.roles.filter((r) => !r.revoked_at);
  const close = () => { setMode(null); setRole(null); setReason(''); act.reset(); };
  const act = useMutation({
    mutationFn: async () => {
      if (mode === 'grant')
        return (await api.POST('/v1/users/{id}/role-assignments', { params: { path: { id: user.id } }, body: { role: role as Role, reason, expires_at: null } })).data;
      if (mode === 'revoke')
        return (await api.POST('/v1/role-assignments/{id}/revoke', { params: { path: { id: role! } }, body: { reason } })).data;
      return (await api.POST('/v1/users/{id}/status', { params: { path: { id: user.id } }, body: { status: user.status === 'active' ? 'disabled' : 'active', reason } })).data;
    },
    onSuccess: () => { close(); void qc.invalidateQueries({ queryKey: ['users'] }); },
  });
  if (user.is_break_glass) return <Text size="xs" c="dimmed">Sealed: use break-glass below</Text>;
  return (
    <>
      <Menu>
        <Menu.Target><Button size="xs" variant="light">Change…</Button></Menu.Target>
        <Menu.Dropdown>
          <Menu.Item onClick={() => setMode('grant')}>Grant role</Menu.Item>
          <Menu.Item onClick={() => setMode('revoke')} disabled={active.length === 0}>Revoke role</Menu.Item>
          <Menu.Item onClick={() => setMode('status')}>{user.status === 'active' ? 'Disable user' : 'Enable user'}</Menu.Item>
        </Menu.Dropdown>
      </Menu>
      <Modal opened={!!mode} onClose={close} title={`${user.display_name}: ${mode === 'status' ? (user.status === 'active' ? 'disable' : 'enable') : `${mode} role`}`}>
        <Stack>
          {mode === 'grant' && <Select label="Role" data={ROLES.filter((r) => !active.some((a) => a.role === r)).map((r) => ({ value: r, label: roleLabel(r) }))} value={role} onChange={setRole} />}
          {mode === 'revoke' && <Select label="Role" data={active.map((a) => ({ value: a.id, label: roleLabel(a.role) }))} value={role} onChange={setRole} />}
          <Textarea label="Reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} required />
          {act.error && <StepUpHint error={act.error} />}
          <Button onClick={() => act.mutate()} disabled={reason.trim().length < 10 || (mode !== 'status' && !role)} loading={act.isPending}>Confirm</Button>
        </Stack>
      </Modal>
    </>
  );
}

/** Break-glass: one admin requests, a different admin approves; roles last 4 hours and every action is flagged. */
export function BreakGlassPanel({ me, users }: { me: Schemas['MeDto']; users: Schemas['UserDto'][] }) {
  const qc = useQueryClient();
  const list = useQuery({ queryKey: ['break-glass'], queryFn: async () => (await api.GET('/v1/break-glass')).data! });
  const sealed = users.filter((u) => u.is_break_glass);
  const [req, setReq] = useState<{ userId: string | null; roles: string[]; reason: string } | null>(null);
  const [decide, setDecide] = useState<{ a: Schemas['BreakGlassActivationDto']; kind: 'approve' | 'end'; reason: string } | null>(null);
  const refresh = () => { void qc.invalidateQueries({ queryKey: ['break-glass'] }); void qc.invalidateQueries({ queryKey: ['users'] }); };
  const request = useMutation({
    mutationFn: async () => (await api.POST('/v1/break-glass/{userId}/requests', {
      params: { path: { userId: req!.userId! } }, body: { roles: req!.roles as Role[], reason: req!.reason },
    })).data!,
    onSuccess: () => { setReq(null); refresh(); },
  });
  const act = useMutation({
    mutationFn: async () => {
      const opts = { params: { path: { id: decide!.a.id } }, body: { reason: decide!.reason } };
      return decide!.kind === 'approve'
        ? (await api.POST('/v1/break-glass/requests/{id}/approve', opts)).data!
        : (await api.POST('/v1/break-glass/requests/{id}/end', opts)).data!;
    },
    onSuccess: () => { setDecide(null); refresh(); },
  });
  return (
    <Paper withBorder p="md">
      <Group justify="space-between" mb="xs">
        <Title order={4}>Break-glass</Title>
        <Button size="xs" color="red" variant="light" disabled={sealed.length === 0} onClick={() => setReq({ userId: null, roles: [], reason: '' })}>Request activation…</Button>
      </Group>
      <Text size="sm" c="dimmed" mb="xs">Emergency accounts are sealed. Activation needs a second admin, lasts 4 hours, raises a critical security event, and every action is marked break-glass. See docs/runbooks/break-glass.md.</Text>
      {list.error && <ErrorBox error={list.error} />}
      <Table>
        <Table.Thead><Table.Tr><Table.Th>Account</Table.Th><Table.Th>Roles</Table.Th><Table.Th>Status</Table.Th><Table.Th>Requested (IST)</Table.Th><Table.Th>Expires (IST)</Table.Th><Table.Th>Reason</Table.Th><Table.Th /></Table.Tr></Table.Thead>
        <Table.Tbody>
          {list.data?.map((a) => (
            <Table.Tr key={a.id}>
              <Table.Td>{a.subject}</Table.Td>
              <Table.Td>{a.roles.map(roleLabel).join(', ')}</Table.Td>
              <Table.Td><Badge color={a.status === 'active' ? 'red' : 'gray'} variant="light">{a.status}</Badge></Table.Td>
              <Table.Td>{formatIst(a.requested_at)}</Table.Td>
              <Table.Td>{formatIst(a.expires_at)}</Table.Td>
              <Table.Td>{a.reason}</Table.Td>
              <Table.Td>
                {a.status === 'pending' && (a.requested_by === me.id
                  ? <Text size="xs" c="dimmed">Another admin approves</Text>
                  : <Button size="xs" color="red" onClick={() => setDecide({ a, kind: 'approve', reason: '' })}>Approve…</Button>)}
                {(a.status === 'pending' || a.status === 'active') && (
                  <Button size="xs" variant="default" ml={4} onClick={() => setDecide({ a, kind: 'end', reason: '' })}>End</Button>
                )}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      <Modal opened={!!req} onClose={() => setReq(null)} title="Request break-glass activation">
        {req && (
          <Stack>
            <Select label="Sealed account" data={sealed.map((u) => ({ value: u.id, label: u.display_name }))} value={req.userId} onChange={(v) => setReq({ ...req, userId: v })} />
            <MultiSelect label="Roles for 4 hours" data={ROLES.map((r) => ({ value: r, label: roleLabel(r) }))} value={req.roles} onChange={(v) => setReq({ ...req, roles: v })} />
            <Textarea label="Reason (incident reference)" value={req.reason} onChange={(e) => setReq({ ...req, reason: e.currentTarget.value })} required />
            {request.error && <StepUpHint error={request.error} />}
            <Button color="red" onClick={() => request.mutate()} loading={request.isPending}
              disabled={!req.userId || req.roles.length === 0 || req.reason.trim().length < 10}>Request</Button>
          </Stack>
        )}
      </Modal>
      <Modal opened={!!decide} onClose={() => setDecide(null)} title={decide?.kind === 'approve' ? 'Approve break-glass' : 'End break-glass'}>
        {decide && (
          <Stack>
            {decide.kind === 'approve' && <Alert color="red">This gives {decide.a.subject} the roles {decide.a.roles.map(roleLabel).join(', ')} for 4 hours.</Alert>}
            <Textarea label="Reason" value={decide.reason} onChange={(e) => setDecide({ ...decide, reason: e.currentTarget.value })} required />
            {act.error && <StepUpHint error={act.error} />}
            <Button color={decide.kind === 'approve' ? 'red' : undefined} onClick={() => act.mutate()} loading={act.isPending}
              disabled={decide.reason.trim().length < 10}>Confirm</Button>
          </Stack>
        )}
      </Modal>
    </Paper>
  );
}
