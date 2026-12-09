import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Badge, Button, Checkbox, Group, Modal, Paper, Select, Stack, Table, Text, TextInput, Textarea, Title } from '@mantine/core';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { StepUpHint } from './Commands';
import { formatIst } from './time';

type Template = Schemas['NoticeTemplateDto'];
const PLACEHOLDERS = '{asset_id} {customer_name} {contract_id} {support_contact}';

/** Notice templates: Security Admin drafts; a different Security Approver publishes (step-up). Published text never changes. */
export function NoticeTemplates({ me, perms }: { me: Schemas['MeDto']; perms: Set<string> }) {
  const qc = useQueryClient();
  const list = useQuery({ queryKey: ['notice-templates'], queryFn: async () => (await api.GET('/v1/notice-templates')).data! });
  const [draft, setDraft] = useState<{ name: string; category: string; body: string; reason: string } | null>(null);
  const [acting, setActing] = useState<{ t: Template; kind: 'publish' | 'retire' } | null>(null);
  const [reason, setReason] = useState('');
  const refresh = () => void qc.invalidateQueries({ queryKey: ['notice-templates'] });
  const create = useMutation({
    mutationFn: async () => (await api.POST('/v1/notice-templates', { body: draft! })).data!,
    onSuccess: () => { setDraft(null); refresh(); },
  });
  const act = useMutation({
    mutationFn: async () => {
      const opts = { params: { path: { id: acting!.t.id } }, body: { reason } };
      return acting!.kind === 'publish'
        ? (await api.POST('/v1/notice-templates/{id}/publish', opts)).data!
        : (await api.POST('/v1/notice-templates/{id}/retire', opts)).data!;
    },
    onSuccess: () => { setActing(null); setReason(''); refresh(); },
  });

  return (
    <Paper withBorder p="md">
      <Group justify="space-between" mb="xs">
        <Title order={4}>Notice templates</Title>
        {perms.has('template_draft') && <Button size="xs" onClick={() => setDraft({ name: '', category: 'administrative', body: '', reason: '' })}>New draft</Button>}
      </Group>
      <Text size="sm" c="dimmed" mb="xs">Only published templates can be sent. Payment notices need an independent approver per send.</Text>
      {list.error && <ErrorBox error={list.error} />}
      <Table striped>
        <Table.Thead><Table.Tr><Table.Th>Name</Table.Th><Table.Th>Category</Table.Th><Table.Th>Text</Table.Th><Table.Th>Status</Table.Th><Table.Th /></Table.Tr></Table.Thead>
        <Table.Tbody>
          {list.data?.map((t) => (
            <Table.Tr key={t.id}>
              <Table.Td>{t.name}{t.version > 0 && ` v${t.version}`}</Table.Td>
              <Table.Td>{t.category}</Table.Td>
              <Table.Td><Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>{t.body}</Text></Table.Td>
              <Table.Td>
                <Badge color={t.status === 'published' ? 'green' : t.status === 'draft' ? 'yellow' : 'gray'} variant="light">{t.status}</Badge>
                {t.approved_at && <Text size="xs" c="dimmed">approved {formatIst(t.approved_at)}</Text>}
              </Table.Td>
              <Table.Td>
                {perms.has('template_publish') && t.status === 'draft' && (
                  t.created_by === me.id
                    ? <Text size="xs" c="dimmed">Your draft: another approver publishes it</Text>
                    : <Button size="xs" onClick={() => setActing({ t, kind: 'publish' })}>Review and publish</Button>
                )}
                {perms.has('template_publish') && t.status === 'published' && (
                  <Button size="xs" variant="default" onClick={() => setActing({ t, kind: 'retire' })}>Retire</Button>
                )}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>

      <Modal opened={!!draft} onClose={() => setDraft(null)} title="Draft a notice template" size="lg">
        {draft && (
          <Stack>
            <TextInput label="Name" value={draft.name} onChange={(e) => setDraft({ ...draft, name: e.currentTarget.value })} required />
            <Select label="Category" data={[{ value: 'administrative', label: 'Administrative' }, { value: 'payment', label: 'Payment (needs an approver per send)' }]}
              value={draft.category} onChange={(v) => setDraft({ ...draft, category: v ?? 'administrative' })} />
            <Textarea label="Text" description={`Neutral, factual wording. Placeholders: ${PLACEHOLDERS}`} autosize minRows={3}
              value={draft.body} onChange={(e) => setDraft({ ...draft, body: e.currentTarget.value })} required />
            <Textarea label="Reason" value={draft.reason} onChange={(e) => setDraft({ ...draft, reason: e.currentTarget.value })} required />
            {create.error && <ErrorBox error={create.error} />}
            <Group justify="flex-end">
              <Button onClick={() => create.mutate()} loading={create.isPending}
                disabled={!draft.name.trim() || !draft.body.trim() || draft.reason.trim().length < 10}>Save draft</Button>
            </Group>
          </Stack>
        )}
      </Modal>
      <Modal opened={!!acting} onClose={() => setActing(null)} title={acting?.kind === 'publish' ? 'Publish template' : 'Retire template'}>
        {acting && (
          <Stack>
            <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>{acting.t.body}</Text>
            <Textarea label="Reason" value={reason} onChange={(e) => setReason(e.currentTarget.value)} required />
            {act.error && <StepUpHint error={act.error} />}
            <Button onClick={() => act.mutate()} disabled={reason.trim().length < 10} loading={act.isPending}>
              {acting.kind === 'publish' ? 'Approve and publish' : 'Retire'}
            </Button>
          </Stack>
        )}
      </Modal>
    </Paper>
  );
}

/** D4 consent flags: default deny; changed only by Security Approver with step-up, a reason, and audit. */
export function CustomerFlags({ perms }: { perms: Set<string> }) {
  const qc = useQueryClient();
  const list = useQuery({ queryKey: ['customers'], queryFn: async () => (await api.GET('/v1/customers')).data! });
  const [edit, setEdit] = useState<(Schemas['CustomerDto'] & { reason: string }) | null>(null);
  const save = useMutation({
    mutationFn: async () => (await api.PUT('/v1/customers/{id}/flags', {
      params: { path: { id: edit!.id } },
      body: { management_disclosed: edit!.management_disclosed, notices_allowed: edit!.notices_allowed, lock_allowed: edit!.lock_allowed, reason: edit!.reason },
    })).data!,
    onSuccess: () => { setEdit(null); void qc.invalidateQueries({ queryKey: ['customers'] }); },
  });
  const yn = (v: boolean) => <Badge color={v ? 'green' : 'gray'} variant="light">{v ? 'yes' : 'no'}</Badge>;
  return (
    <Paper withBorder p="md">
      <Title order={4} mb="xs">Customer flags</Title>
      <Text size="sm" c="dimmed" mb="xs">The CRM does not hold these: they start as “no” and are set here from the signed customer agreement.</Text>
      {list.error && <ErrorBox error={list.error} />}
      <Table striped>
        <Table.Thead>
          <Table.Tr><Table.Th>Customer</Table.Th><Table.Th>CRM ID</Table.Th><Table.Th>Management disclosed</Table.Th><Table.Th>Notices</Table.Th><Table.Th>Lock</Table.Th><Table.Th>Changed</Table.Th><Table.Th /></Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {list.data?.map((c) => (
            <Table.Tr key={c.id}>
              <Table.Td>{c.name}</Table.Td>
              <Table.Td>{c.erp_customer_id}</Table.Td>
              <Table.Td>{yn(c.management_disclosed)}</Table.Td>
              <Table.Td>{yn(c.notices_allowed)}</Table.Td>
              <Table.Td>{yn(c.lock_allowed)}</Table.Td>
              <Table.Td>{formatIst(c.flags_updated_at)}</Table.Td>
              <Table.Td>{perms.has('customer_flags_manage') && <Button size="xs" variant="light" onClick={() => setEdit({ ...c, reason: '' })}>Change</Button>}</Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      <Modal opened={!!edit} onClose={() => setEdit(null)} title={`Flags for ${edit?.name ?? ''}`}>
        {edit && (
          <Stack>
            <Checkbox label="Management by RDC disclosed to the customer" checked={edit.management_disclosed}
              onChange={(e) => setEdit({ ...edit, management_disclosed: e.currentTarget.checked })} />
            <Checkbox label="Notices allowed" checked={edit.notices_allowed} onChange={(e) => setEdit({ ...edit, notices_allowed: e.currentTarget.checked })} />
            <Checkbox label="Lock allowed" checked={edit.lock_allowed} onChange={(e) => setEdit({ ...edit, lock_allowed: e.currentTarget.checked })} />
            <Textarea label="Reason (e.g. agreement clause)" value={edit.reason} onChange={(e) => setEdit({ ...edit, reason: e.currentTarget.value })} required />
            {save.error && <StepUpHint error={save.error} />}
            <Button onClick={() => save.mutate()} disabled={edit.reason.trim().length < 10} loading={save.isPending}>Save</Button>
          </Stack>
        )}
      </Modal>
    </Paper>
  );
}
