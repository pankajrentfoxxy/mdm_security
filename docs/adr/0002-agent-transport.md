# ADR-0002: Agent transport is HTTPS long-poll plus heartbeat POST

Status: accepted (Phase 0); implemented in Phases 1–2 (wake-up mechanism decided in Phase 2, below)

## Context
Requirement: online command receipt within 60 s at p95; no inbound ports on laptops; mTLS with a per-device certificate terminated at the Agent Gateway; 10,000 simulated devices.

## Decision
- The agent calls `GET /v1/agents/commands?wait=30` (long-poll, 30 s server hold, immediate re-poll) and `POST /v1/agents/heartbeat` on its interval.
- A command queued for an online device is delivered on its open long-poll. Backend instances wake waiting polls via a RabbitMQ fanout (or PostgreSQL `LISTEN/NOTIFY` if simpler at pilot scale; decided in Phase 2 with load-test data).
- Worst-case receipt latency for an online device ≈ poll reconnect time, well under 60 s.

## Alternatives
- SignalR/WebSockets: lower latency, but sticky sessions behind the mTLS gateway, more moving parts in the agent, harder to reason about at the proxy. Revisit only if long-poll misses the 60 s target.
- Pure periodic polling at the heartbeat interval: fails the 60 s target.

## Consequences
- 10,000 devices ≈ 10,000 held HTTP requests per backend fleet; Kestrel handles this with async I/O. Load test in Phase 4 proves it.
- Everything is plain HTTPS: easy to proxy, inspect and rate-limit at the gateway.

## Phase 2 decision: wake-up through RabbitMQ
- The outbox relay publishes `command.dispatch` to the topic exchange `rdc.events` with publisher confirms.
- Every API instance consumes on an exclusive auto-delete queue, and the message wakes that device's waiting long-poll.
- A long-poll always re-reads the database before it waits, so a missed wake-up costs at most one poll cycle (≤ 30 s), never a lost command.
- Without `RabbitMq:Uri` (tests, single node) the relay delivers to in-process subscribers.
- Simulator measurement: 50 devices, 100 commands, receipt p95 0.15 s (client side) / 0.07 s (server `delivered_at − queued_at`).
