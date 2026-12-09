# Runbook: RDC device CA

The device CA signs every agent client certificate. Its private key lives only in the KMS (`KeyPurpose.DeviceCa`); RDC never sees it.

## Development
`DeviceCa:DevBootstrap=true` (set in `appsettings.Development.json`): on first use the API creates a self-signed
"RDC Device CA (DEV)" certificate from the dev KMS key and writes it to `.local/rdc-device-ca.pem`. Both files are git-ignored.
Deleting `.local/` invalidates every enrolled dev device (re-enroll them).

## Production (humans, not Claude)
1. Create an EC P-256 (or RSA 3072) **HSM-backed, non-exportable** key in Key Vault / KMS for the device CA.
2. Create the CA certificate (10 years, `CA:true, pathlen:0`, keyCertSign + cRLSign) signed by that key — in an offline ceremony
   with two people present. Record it in the audit log manually.
3. Store the CA certificate (public, PEM) where the API reads `DeviceCa:CertificatePath`. Keep `DevBootstrap=false`.
4. Never commit the CA certificate's key, a PFX, or a KMS credential to the repo.

## Revoking a device
Revocation is the enrollment status (`revoked`/`superseded`). The Phase 4 lifecycle flows (return, re-enroll, decommission) do this
with an audit entry. A revoked device's next request gets 401 `cert_invalid` and a `unenrolled_telemetry` security event.

## Rotation
Issue the new CA, deploy it alongside the old one (trust both), let 90-day device certs renew under the new CA, then retire the old.
Multi-CA trust is a Phase 4 item; until then rotation requires re-enrollment.
