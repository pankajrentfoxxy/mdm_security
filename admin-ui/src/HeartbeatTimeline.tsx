import { useState } from 'react';
import { Table } from '@mantine/core';
import type { Schemas } from './api/client';
import { formatIst } from './time';

type Bucket = Schemas['HeartbeatBucketDto'];

const hourIst = new Intl.DateTimeFormat('en-IN', { timeZone: 'Asia/Kolkata', hour: '2-digit', minute: '2-digit', hour12: false });

/**
 * Hourly heartbeats received (bars, one blue series) against the expected count (dashed reference line).
 * Gaps mean missed heartbeats — never anything more. Inline SVG; per-bar hover tooltip; table view for screen readers.
 */
export function HeartbeatTimeline({ buckets }: { buckets: Bucket[] }) {
  const [hover, setHover] = useState<number | null>(null);
  const [showTable, setShowTable] = useState(false);
  if (buckets.length === 0) return null;

  const W = 1100, H = 190, left = 32, right = 8, top = 12, bottom = 24;
  const plotW = W - left - right, plotH = H - top - bottom;
  const expected = buckets[0]?.expected ?? 0;
  const max = Math.max(expected, ...buckets.map((b) => b.received), 1);
  const y = (v: number) => top + plotH - (v / max) * plotH;
  const slot = plotW / buckets.length;
  const barW = Math.min(24, Math.max(2, slot - 2)); // ≤24px, 2px surface gap between bars
  const tickEvery = Math.ceil(buckets.length / 8);
  const hovered = hover === null ? null : buckets[hover];
  const total = buckets.reduce((s, b) => s + b.received, 0);

  return (
    <div style={{ position: 'relative' }} className="rdc-chart">
      <svg viewBox={`0 0 ${W} ${H}`} width="100%" role="img"
        aria-label={`Heartbeats per hour, last ${buckets.length} hours: ${total} received, ${expected} expected per hour.`}>
        {[0, Math.round(max / 2), max].map((v) => (
          <g key={v}>
            <line x1={left} x2={W - right} y1={y(v)} y2={y(v)} stroke="var(--rdc-grid)" strokeWidth={1} />
            <text x={left - 6} y={y(v)} dy="0.32em" textAnchor="end" fontSize={11} fill="var(--rdc-ink-2)">{v}</text>
          </g>
        ))}
        {buckets.map((b, i) => {
          const x = left + i * slot + (slot - barW) / 2;
          const h = Math.max(0, top + plotH - y(b.received));
          const r = Math.min(4, barW / 2, h);
          return (
            <g key={b.hour} onMouseEnter={() => setHover(i)} onMouseLeave={() => setHover(null)}>
              {/* hit target: the whole slot, taller than the mark */}
              <rect x={left + i * slot} y={top} width={slot} height={plotH} fill="transparent" />
              {h > 0 && (
                <path
                  d={`M${x},${top + plotH} v${-(h - r)} q0,${-r} ${r},${-r} h${barW - 2 * r} q${r},0 ${r},${r} v${h - r} z`}
                  fill="var(--rdc-series-1)" opacity={hover === null || hover === i ? 1 : 0.55}
                />
              )}
              {i % tickEvery === 0 && (
                <text x={left + i * slot + slot / 2} y={H - 6} textAnchor="middle" fontSize={11} fill="var(--rdc-ink-2)">
                  {hourIst.format(new Date(b.hour))}
                </text>
              )}
            </g>
          );
        })}
        <line x1={left} x2={W - right} y1={top + plotH} y2={top + plotH} stroke="var(--rdc-axis)" strokeWidth={1} />
        <line x1={left} x2={W - right} y1={y(expected)} y2={y(expected)} stroke="var(--rdc-ink-2)" strokeWidth={1.5} strokeDasharray="4 4" />
        <text x={W - right} y={y(expected) - 4} textAnchor="end" fontSize={11} fill="var(--rdc-ink-2)">expected {expected}/h</text>
      </svg>
      {hovered && (
        <div role="tooltip" style={{
          position: 'absolute', top: 0, left: `${((left + hover! * slot + slot / 2) / W) * 100}%`, transform: 'translate(-50%, -100%)',
          background: 'var(--rdc-surface)', color: 'var(--rdc-ink-1)', border: '1px solid var(--rdc-grid)', borderRadius: 6,
          padding: '4px 8px', fontSize: 12, whiteSpace: 'nowrap', pointerEvents: 'none',
        }}>
          {formatIst(hovered.hour)}: <b>{hovered.received}</b> of {hovered.expected} expected
        </div>
      )}
      <button type="button" onClick={() => setShowTable((s) => !s)}
        style={{ background: 'none', border: 0, color: 'var(--rdc-ink-2)', cursor: 'pointer', fontSize: 12, padding: 0 }}>
        {showTable ? 'Hide table' : 'Show as table'}
      </button>
      {showTable && (
        <Table striped mt="xs">
          <Table.Thead><Table.Tr><Table.Th>Hour (IST)</Table.Th><Table.Th>Received</Table.Th><Table.Th>Expected</Table.Th></Table.Tr></Table.Thead>
          <Table.Tbody>
            {buckets.map((b) => (
              <Table.Tr key={b.hour}><Table.Td>{formatIst(b.hour)}</Table.Td><Table.Td>{b.received}</Table.Td><Table.Td>{b.expected}</Table.Td></Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </div>
  );
}
