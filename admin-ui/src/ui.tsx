import type { ReactNode } from 'react';
import { ActionIcon, Badge, Box, Group, Paper, Popover, Stack, Text, ThemeIcon, Title } from '@mantine/core';
import {
  IconAlertTriangle, IconCircleCheck, IconCircleX, IconHelpCircle, IconInfoCircle, IconQuestionMark, type Icon,
} from '@tabler/icons-react';

/** Page title, one plain-language sentence saying what the page is for, and the page's main actions. */
export function PageHeader({ title, description, actions, eyebrow }: { title: ReactNode; description?: ReactNode; actions?: ReactNode; eyebrow?: ReactNode }) {
  return (
    <Group justify="space-between" align="flex-end" mb="lg" wrap="wrap" gap="md">
      <Box maw={760}>
        {eyebrow && <Box mb={4}>{eyebrow}</Box>}
        <Title order={2} fz={26}>{title}</Title>
        {description && <Text c="dimmed" mt={4}>{description}</Text>}
      </Box>
      {actions && <Group gap="sm">{actions}</Group>}
    </Group>
  );
}

/** A titled card. */
export function Section({ title, description, actions, children, p = 'lg' }: {
  title?: ReactNode; description?: ReactNode; actions?: ReactNode; children: ReactNode; p?: string;
}) {
  return (
    <Paper p={p}>
      {(title || actions) && (
        <Group justify="space-between" align="flex-start" mb={description ? 4 : 'md'} wrap="nowrap">
          {title && <Title order={4} fz="lg">{title}</Title>}
          {actions && <Group gap="xs">{actions}</Group>}
        </Group>
      )}
      {description && <Text size="sm" c="dimmed" mb="md">{description}</Text>}
      {children}
    </Paper>
  );
}

/** A number that matters, with what it means. Optional click-through. */
export function StatCard({ label, value, hint, icon: I, color = 'ds', onClick }: {
  label: string; value: ReactNode; hint?: ReactNode; icon: Icon; color?: string; onClick?: () => void;
}) {
  return (
    <Paper p="lg" onClick={onClick} style={onClick ? { cursor: 'pointer' } : undefined} role={onClick ? 'button' : undefined}
      tabIndex={onClick ? 0 : undefined} onKeyDown={onClick ? (e) => { if (e.key === 'Enter') onClick(); } : undefined}>
      <Group justify="space-between" align="flex-start" wrap="nowrap">
        <div>
          <Text size="sm" c="dimmed" fw={600}>{label}</Text>
          <Text fz={30} fw={700} lh={1.2} mt={6}>{value}</Text>
          {hint && <Text size="xs" c="dimmed" mt={4}>{hint}</Text>}
        </div>
        <ThemeIcon variant="light" color={color} size={42} radius="md"><I size={24} stroke={1.6} /></ThemeIcon>
      </Group>
    </Paper>
  );
}

type Tone = 'good' | 'warn' | 'bad' | 'neutral' | 'info';
const TONE: Record<Tone, { color: string; icon: Icon }> = {
  good: { color: 'green', icon: IconCircleCheck },
  warn: { color: 'yellow', icon: IconAlertTriangle },
  bad: { color: 'red', icon: IconCircleX },
  neutral: { color: 'gray', icon: IconQuestionMark },
  info: { color: 'blue', icon: IconInfoCircle },
};

/** Status is always icon + words, never colour alone. */
export function Status({ tone, children, size = 'md' }: { tone: Tone; children: ReactNode; size?: 'sm' | 'md' | 'lg' }) {
  const t = TONE[tone];
  return <Badge color={t.color} size={size} leftSection={<t.icon size={14} />}>{children}</Badge>;
}

/** Nothing to show yet: say why, and what to do next. */
export function EmptyState({ icon: I, title, children, action }: { icon: Icon; title: string; children?: ReactNode; action?: ReactNode }) {
  return (
    <Stack align="center" gap="xs" py="xl" ta="center">
      <ThemeIcon variant="light" color="gray" size={56} radius="xl"><I size={30} stroke={1.5} /></ThemeIcon>
      <Text fw={600} mt="xs">{title}</Text>
      {children && <Text size="sm" c="dimmed" maw={460}>{children}</Text>}
      {action}
    </Stack>
  );
}

/** A small "?" that explains a term in plain words. */
export function Help({ children }: { children: ReactNode }) {
  return (
    <Popover width={300} withArrow shadow="md">
      <Popover.Target>
        <ActionIcon variant="subtle" color="gray" size="sm" aria-label="What does this mean?"><IconHelpCircle size={16} /></ActionIcon>
      </Popover.Target>
      <Popover.Dropdown><Text size="sm">{children}</Text></Popover.Dropdown>
    </Popover>
  );
}

/** Label/value pairs in a grid. */
export function Facts({ items, cols = 2 }: { items: [ReactNode, ReactNode][]; cols?: number }) {
  return (
    <Box style={{ display: 'grid', gridTemplateColumns: `repeat(${cols}, minmax(0, 1fr))`, gap: '14px 24px' }}>
      {items.map(([k, v], i) => (
        <div key={i}>
          <Text size="xs" c="dimmed" fw={600} tt="uppercase" style={{ letterSpacing: '0.04em' }}>{k}</Text>
          <Text size="sm" mt={2}>{v ?? '—'}</Text>
        </div>
      ))}
    </Box>
  );
}
