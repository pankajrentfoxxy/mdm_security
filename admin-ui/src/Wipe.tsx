import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Alert, Anchor, Button, Checkbox, Group, Modal, Select, Stack, Table, Text, TextInput, Textarea } from '@mantine/core';
import { IconAlertTriangle, IconEraser } from '@tabler/icons-react';
import { api, type Schemas } from './api/client';
import { ErrorBox } from './ErrorBox';
import { StepUpHint } from './Commands';
import { navigate } from './router';
import { formatIst } from './time';
import { EmptyState, Section, Status } from './ui';

// ADR-0026: remote wipe. Nothing here may say "erased" before a person has verified it.

type Wipe = Schemas['WipeDto'];
const PURPOSE: Record<string, { label: string; legal: string; help: string }> = {
  wipe_return_sanitisation: { label: 'Returned laptop: erase before the next use', legal: 'Contract clause', help: 'For a laptop that is back in your hands.' },
  wipe_stolen: { label: 'Stolen laptop', legal: 'Police complaint number', help: 'For a confirmed theft. Lost mode (stolen) must have been on for 72 hours first, or you explain below why not.' },
  wipe_customer_requested: { label: 'The customer asked for it', legal: 'Reference of their written request', help: 'The laptop shows a final message, then waits 5 minutes before it starts.' },
};
const STATE: Record<string, { tone: 'good' | 'warn' | 'bad' | 'neutral' | 'info'; text: string }> = {
  pending: { tone: 'info', text: 'Waiting' }, sent: { tone: 'warn', text: 'Sent, no answer: not verified' }, started: { tone: 'warn', text: 'Started: not verified' },
  verified: { tone: 'good', text: 'Erased, verified' }, not_applied: { tone: 'neutral', text: 'Did not happen' },
};

export function WipeStatus({ wipe }: { wipe: Wipe }) {
  if (wipe.still_reporting && !wipe.verified_at) return <Status tone="bad">Not erased: the laptop is still reporting</Status>;
  return <Status tone={STATE[wipe.state]?.tone ?? 'neutral'}>{STATE[wipe.state]?.text ?? wipe.state}</Status>;
}

/** What both approvers must read before they type the asset ID. */
export function WipeSummary({ wipe }: { wipe: Wipe }) {
  return (
    <Stack gap={4}>
      <Text size="sm"><b>Purpose:</b> {PURPOSE[wipe.purpose]?.label ?? wipe.purpose}</Text>
      <Text size="sm"><b>{PURPOSE[wipe.purpose]?.legal ?? 'Legal reference'}:</b> {wipe.legal_reference}</Text>
      {wipe.safeguard_override && <Alert color="orange" title="The 72 hours of Lost mode are being skipped">{wipe.safeguard_override}</Alert>}
    </Stack>
  );
}

/** The safety switch in front of every wipe: off unless a Security Approver allows this one laptop, for 7 days. */
function WipePermit({ device, permit, canSet }: { device: Schemas['DeviceDetailDto']; permit: Schemas['WipePermitDto']; canSet: boolean }) {
  const id = device.id;
  const qc = useQueryClient();
  const [turn, setTurn] = useState<'on' | 'off' | null>(null);
  const [assetId, setAssetId] = useState('');
  const [reason, setReason] = useState('');
  const close = () => { setTurn(null); setAssetId(''); setReason(''); save.reset(); };
  const save = useMutation({
    mutationFn: async () => (await api.PUT('/v1/devices/{id}/wipe-permit', {
      params: { path: { id } }, body: { allowed: turn === 'on', confirm_asset_id: turn === 'on' ? assetId.trim() : null, reason: reason.trim() },
    })).data!,
    onSuccess: () => { close(); void qc.invalidateQueries({ queryKey: ['wipe-permit', id] }); },
  });
  const on = permit.allowed;
  return (
    <Alert color={on ? 'orange' : 'gray'} mb="md" title={on ? 'Wipe is allowed for this laptop' : 'Wipe is off for this laptop'}>
      <Stack gap="xs" align="flex-start">
        <Text size="sm">
          {permit.by_operator ? 'The server operator has allowed it.'
            : on ? `Until ${formatIst(permit.expires_at)}, then it switches off by itself. Each wipe still needs a request and two approvals.`
            : permit.can_change ? 'It cannot be erased until a Security Approver allows it here. Only allow a laptop you are ready to lose.'
            : 'Only the server operator can allow it.'}
        </Text>
        {canSet && permit.can_change && !permit.by_operator && (
          <Button size="xs" variant="light" color={on ? 'gray' : 'orange'} onClick={() => setTurn(on ? 'off' : 'on')}>{on ? 'Stop allowing wipe…' : 'Allow wipe…'}</Button>
        )}
      </Stack>
      <Modal opened={!!turn} onClose={close} title={`${turn === 'off' ? 'Stop allowing' : 'Allow'} wipe: ${device.rentfoxxy_asset_id}`}>
        <Stack>
          <Text size="sm">{turn === 'off' ? 'A wipe the laptop has not picked up yet will not run.' : 'This erases nothing by itself. For 7 days, a Security Admin can request a wipe, and two Security Approvers can approve it.'}</Text>
          {turn === 'on' && <TextInput label={`Type the asset ID, ${device.rentfoxxy_asset_id}, to confirm`} value={assetId} onChange={(e) => setAssetId(e.currentTarget.value)} autoComplete="off" required />}
          <Textarea label="Reason (recorded in the audit log)" description="At least 10 characters." value={reason} onChange={(e) => setReason(e.currentTarget.value)} maxLength={500} autosize minRows={2} required />
          {save.error && <StepUpHint error={save.error} />}
          <Group justify="flex-end">
            <Button variant="default" onClick={close}>Cancel</Button>
            <Button color={turn === 'off' ? 'ds' : 'orange'} onClick={() => save.mutate()} loading={save.isPending}
              disabled={reason.trim().length < 10 || (turn === 'on' && assetId.trim() !== device.rentfoxxy_asset_id)}>{turn === 'off' ? 'Stop allowing' : 'Allow wipe'}</Button>
          </Group>
        </Stack>
      </Modal>
    </Alert>
  );
}

export function WipePanel({ device, perms, meId }: { device: Schemas['DeviceDetailDto']; perms: Set<string>; meId?: string }) {
  const id = device.id;
  const qc = useQueryClient();
  const wipes = useQuery({ queryKey: ['wipes', id], refetchInterval: 30_000, queryFn: async () => (await api.GET('/v1/devices/{id}/wipes', { params: { path: { id } } })).data! });
  const permit = useQuery({ queryKey: ['wipe-permit', id], refetchInterval: 30_000, queryFn: async () => (await api.GET('/v1/devices/{id}/wipe-permit', { params: { path: { id } } })).data! });
  const [asking, setAsking] = useState(false);
  const [purpose, setPurpose] = useState<string | null>(null);
  const [legal, setLegal] = useState('');
  const [override, setOverride] = useState('');
  const [reason, setReason] = useState('');
  const [assetId, setAssetId] = useState('');
  const [ack, setAck] = useState(false);
  const [verifying, setVerifying] = useState<Wipe | null>(null);
  const [method, setMethod] = useState('technician_inspection');
  const [evidence, setEvidence] = useState('');
  const refresh = () => { void qc.invalidateQueries({ queryKey: ['wipes', id] }); void qc.invalidateQueries({ queryKey: ['commands'] }); };
  const send = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/commands', {
      params: { path: { id } },
      body: {
        type: purpose!, reason, expires_in_seconds: null, business_critical_acknowledged: device.business_critical && ack,
        payload: { legal_reference: legal.trim(), confirm_asset_id: assetId.trim(), ...(purpose === 'wipe_stolen' && override.trim() ? { safeguard_override: override.trim() } : {}) } as never,
      },
    })).data!,
    onSuccess: () => { close(); refresh(); },
  });
  const verify = useMutation({
    mutationFn: async () => (await api.POST('/v1/devices/{id}/wipes/{wipeId}/verify', { params: { path: { id, wipeId: verifying!.id } }, body: { method, evidence_ref: evidence.trim() } })).data!,
    onSuccess: () => { setVerifying(null); setEvidence(''); refresh(); },
  });
  const close = () => { setAsking(false); setPurpose(null); setLegal(''); setOverride(''); setReason(''); setAssetId(''); setAck(false); send.reset(); };
  const ok = !!purpose && legal.trim().length >= 5 && reason.trim().length >= 20 && assetId.trim() === device.rentfoxxy_asset_id && ack
    && (override.trim() === '' || override.trim().length >= 20);
  const open = wipes.data?.some((w) => w.state === 'pending');

  return (
    <Section title="Remote wipe" description="Erases Windows and everything on the laptop. It cannot be undone or stopped once the laptop has received it."
      actions={perms.has('command_request_sensitive') && !open && permit.data?.allowed && <Button variant="light" color="red" leftSection={<IconEraser size={16} />} onClick={() => setAsking(true)}>Request wipe…</Button>}>
      {wipes.error && <ErrorBox error={wipes.error} />}
      {permit.error && <ErrorBox error={permit.error} />}
      {permit.data && <WipePermit device={device} permit={permit.data} canSet={perms.has('wipe_permit')} />}
      {wipes.data?.length === 0 && <EmptyState icon={IconEraser} title="No wipe has been requested">Two Security Approvers other than the requester must agree to each one.</EmptyState>}
      {!!wipes.data?.length && (
        <Table.ScrollContainer minWidth={700}>
          <Table>
            <Table.Thead><Table.Tr><Table.Th>State</Table.Th><Table.Th>Purpose</Table.Th><Table.Th>Requested (IST)</Table.Th><Table.Th>Proof</Table.Th><Table.Th /></Table.Tr></Table.Thead>
            <Table.Tbody>
              {wipes.data.map((w) => (
                <Table.Tr key={w.id}>
                  <Table.Td><WipeStatus wipe={w} /></Table.Td>
                  <Table.Td><Text size="sm">{PURPOSE[w.purpose]?.label ?? w.purpose}</Text><Text size="xs" c="dimmed">{w.legal_reference}</Text></Table.Td>
                  <Table.Td style={{ whiteSpace: 'nowrap' }}>{formatIst(w.created_at)}</Table.Td>
                  <Table.Td><Text size="sm">{w.verified_at ? `${w.evidence_ref}, ${formatIst(w.verified_at)}` : 'None yet'}</Text></Table.Td>
                  <Table.Td>
                    <Group gap="xs" wrap="nowrap">
                      {(w.state === 'started' || w.state === 'sent') && !w.still_reporting && perms.has('decommission_verify') && w.requested_by !== meId
                        && <Button size="xs" variant="light" onClick={() => setVerifying(w)}>Verify…</Button>}
                      <Anchor component="button" size="sm" onClick={() => navigate(`/commands/${w.id}`)}>Details</Anchor>
                    </Group>
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}

      <Modal opened={asking} onClose={close} title={`Request a wipe: ${device.rentfoxxy_asset_id}`} size="lg">
        <Stack>
          <Alert color="red" icon={<IconAlertTriangle size={18} />} title="This destroys all data on the laptop">
            Windows, every file and the Devisafe agent are erased, and the drive is cleaned. On some models the laptop may not start afterwards and Windows must be
            installed again from a USB stick. Two Security Approvers other than you must approve.
          </Alert>
          <Select label="Purpose" data={Object.entries(PURPOSE).map(([value, p]) => ({ value, label: p.label }))} value={purpose} onChange={setPurpose} required />
          {purpose && <Text size="sm" c="dimmed">{PURPOSE[purpose]?.help}</Text>}
          <TextInput label={purpose ? PURPOSE[purpose]?.legal : 'Legal reference'} description="Kept as the legal record. A reference, not the document." value={legal} onChange={(e) => setLegal(e.currentTarget.value)} maxLength={200} required />
          {purpose === 'wipe_stolen' && <Textarea label="Skip the 72 hours of Lost mode? Explain why (optional)" description="At least 20 characters. Both approvers see this." value={override}
            onChange={(e) => setOverride(e.currentTarget.value)} maxLength={500} autosize minRows={2} />}
          <Textarea label="Reason (recorded in the audit log)" description="At least 20 characters." value={reason} onChange={(e) => setReason(e.currentTarget.value)} autosize minRows={2} required />
          <TextInput label={`Type the asset ID, ${device.rentfoxxy_asset_id}, to confirm`} value={assetId} onChange={(e) => setAssetId(e.currentTarget.value)} autoComplete="off" required />
          <Checkbox checked={ack} onChange={(e) => setAck(e.currentTarget.checked)}
            label={`I have checked the device, and I understand the data cannot be recovered.${device.business_critical ? ' This device is business-critical for the customer.' : ''}`} />
          {send.error && <StepUpHint error={send.error} />}
          <Group justify="flex-end">
            <Button variant="default" onClick={close}>Cancel</Button>
            <Button color="red" onClick={() => send.mutate()} loading={send.isPending} disabled={!ok}>Request wipe</Button>
          </Group>
        </Stack>
      </Modal>

      <Modal opened={!!verifying} onClose={() => { setVerifying(null); verify.reset(); }} title={`Verify the wipe: ${device.rentfoxxy_asset_id}`} size="md">
        <Stack>
          <Text size="sm">Confirm only what someone has seen: the laptop in front of them shows the first Windows setup screen, and the serial number matches.</Text>
          <Select label="How was it checked?" value={method} onChange={(v) => setMethod(v ?? method)} allowDeselect={false}
            data={[{ value: 'technician_inspection', label: 'A technician looked at the laptop' }, { value: 'autopilot_setup_screen', label: 'It appeared at the setup screen in Autopilot' }]} />
          <TextInput label="Evidence reference" description="For example a photo or job number." value={evidence} onChange={(e) => setEvidence(e.currentTarget.value)} maxLength={200} required />
          {verify.error && <StepUpHint error={verify.error} />}
          <Button onClick={() => verify.mutate()} loading={verify.isPending} disabled={evidence.trim().length < 5}>Confirm it is erased</Button>
        </Stack>
      </Modal>
    </Section>
  );
}
