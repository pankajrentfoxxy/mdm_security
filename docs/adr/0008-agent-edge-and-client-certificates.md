# ADR-0008: Agent edge — separate port, client certificates, optional TLS-terminating gateway

Status: accepted (Phase 1). **Amended by ADR-0016 (M1): per-tenant keys, CA intermediates and envelope tenant_id.**

## Context
Agents authenticate with an X.509 client certificate issued by the RDC device CA (ADR-0004). Production may put a load balancer
or gateway in front of the API that terminates TLS, so the API cannot always see the TLS handshake.

## Decision
- Agent endpoints and admin endpoints are served on **different listeners**. `AgentAuth:AgentPort` names the agent port;
  admin routes answer 404 there and agent routes answer 404 everywhere else. The agent listener requests (does not require) a
  client certificate so enrollment (token only) can use it too.
- Kestrel accepts any client certificate at the TLS layer; `AgentAuthMiddleware` then decides: chain must build to the RDC device
  CA (custom trust store, clientAuth EKU, in validity) **and** the SHA-256 thumbprint must belong to an `active` enrollment.
  Revocation = enrollment status in the database (no CRL/OCSP in MVP).
- Behind a TLS-terminating gateway, the gateway verifies the client cert and forwards it in `AgentAuth:ForwardedCertHeader`
  (base64 DER or URL-encoded PEM). The API accepts that header **only** with the shared `AgentAuth:GatewaySecret` header
  (constant-time compare). Without the secret configured the header is ignored. The API must not be reachable except via the gateway
  in that topology (network rule).
- Failures return 401 `cert_invalid`/`cert_required` and write a `security_events` row (`cert_invalid` for foreign chains,
  `unenrolled_telemetry` for unknown/revoked/superseded certificates). Never an automatic action.
- The device identity is taken from the certificate only; body fields never identify the device.

## Consequences
- Simple to run locally (Kestrel mTLS on 5443) and behind Azure Application Gateway / AWS ALB mTLS.
- The shared secret is an extra secret to rotate (Key Vault). A future option is the gateway's signed header or private link only.
- Rejected requests each create a row; de-duplication is a noted follow-up if a broken agent floods it.
