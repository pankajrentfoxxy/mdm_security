-- RDC integration tables for the CRM database. Additive only: no existing CRM table or column is changed.
-- rdc_outbox: CRM -> RDC events, written in the SAME transaction as the CRM business change.
CREATE TABLE IF NOT EXISTS rdc_outbox (
  id              bigserial PRIMARY KEY,
  message_id      uuid        NOT NULL UNIQUE,
  type            varchar(64) NOT NULL,
  payload         jsonb       NOT NULL,   -- the full wire message (envelope + data)
  occurred_at     timestamptz NOT NULL DEFAULT now(),
  status          varchar(16) NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'delivered', 'failed', 'dead_lettered')),
  attempts        int         NOT NULL DEFAULT 0,
  next_attempt_at timestamptz NULL,
  last_error      text        NULL,
  delivered_at    timestamptz NULL
);
CREATE INDEX IF NOT EXISTS ix_rdc_outbox_due ON rdc_outbox (status, next_attempt_at) WHERE status IN ('pending', 'failed');

-- rdc_inbox: RDC -> CRM events (device.enrolled, qc_passed, presence_changed, tamper_alert, decommissioned), deduplicated.
-- Stored for display/reporting only; nothing in the CRM acts on them automatically.
CREATE TABLE IF NOT EXISTS rdc_inbox (
  message_id  uuid        PRIMARY KEY,
  type        varchar(64) NOT NULL,
  device_id   uuid        NULL,
  payload     jsonb       NOT NULL,
  received_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_rdc_inbox_device ON rdc_inbox (device_id, received_at DESC);
