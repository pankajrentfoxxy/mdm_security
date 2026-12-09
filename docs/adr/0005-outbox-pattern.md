# ADR-0005: Transactional outbox in PostgreSQL, relayed to RabbitMQ

Status: accepted (Phase 0 table); relay implemented in Phase 2

## Context
A command must never be queued without its state change being committed, and vice versa. ERP events must be delivered at least once and processed exactly once in effect.

## Decision
- `outbox_messages` is written in the same transaction as the business change. A relay publishes unpublished rows to RabbitMQ and marks `published_at`.
- Consumers are idempotent: command dispatch keys on `command_id`; ERP inbox dedupes on `message_id` (`erp_event_inbox` PK).
- The audit row is also written in the same transaction (`IAuditLog.AppendAsync` refuses to run outside one).

## Alternatives
- Publish to RabbitMQ directly after commit: loses messages on crash between commit and publish.
- Distributed transactions: unsupported/undesirable.

## Consequences
- Delivery is at-least-once everywhere; every consumer must tolerate duplicates (agent executes each `command_id` at most once and re-sends the stored result).
