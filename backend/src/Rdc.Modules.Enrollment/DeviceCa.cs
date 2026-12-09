using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;

namespace Rdc.Modules.Enrollment;

public sealed class DeviceCaOptions
{
    /// <summary>Pre-tenancy device CA (RentFoxxy, tenant #1). Only validates certificates issued before M1, until they expire.</summary>
    public string CertificatePath { get; set; } = ".local/rdc-device-ca.pem";
    /// <summary>Platform root CA certificate. Its key is the KMS PlatformRootCa key; it signs one intermediate per tenant.</summary>
    public string RootCertificatePath { get; set; } = ".local/rdc-platform-root-ca.pem";
    /// <summary>Dev only: create a self-signed root from the KMS key if the file is missing. Production root is created by humans (runbook).</summary>
    public bool DevBootstrap { get; set; }
    public int ClientCertValidityDays { get; set; } = 90;
}

/// <summary>
/// Device client certificates (RDC-002, ADR-0016). Platform root → one intermediate per tenant (key DeviceCa:{tenant} in KMS)
/// → device certificates. A device cert names its tenant in the subject (O=tenant:{id}); validation accepts it only if it chains
/// through that same tenant's intermediate, so one tenant's CA can never vouch for another tenant's device.
/// No private key leaves the KMS.
/// </summary>
public sealed class DeviceCa
{
    public static readonly Oid ClientAuth = new("1.3.6.1.5.5.7.3.2");
    private const string TenantPrefix = "tenant:";
    private readonly IKms _kms;
    private readonly DeviceCaOptions _o;
    private readonly Lazy<X509Certificate2?> _legacy;
    private readonly Lazy<X509Certificate2> _root;
    private readonly ConcurrentDictionary<Guid, X509Certificate2> _intermediates = new();

    public DeviceCa(IKms kms, IOptions<DeviceCaOptions> options)
    {
        _kms = kms;
        _o = options.Value;
        _legacy = new Lazy<X509Certificate2?>(() => File.Exists(_o.CertificatePath) ? Load(File.ReadAllText(_o.CertificatePath)) : null);
        _root = new Lazy<X509Certificate2>(LoadOrBootstrapRoot);
    }

    public X509Certificate2 Root => _root.Value;

    private X509Certificate2 LoadOrBootstrapRoot()
    {
        if (File.Exists(_o.RootCertificatePath)) return Load(File.ReadAllText(_o.RootCertificatePath));
        if (!_o.DevBootstrap)
            throw new InvalidOperationException($"Platform root CA certificate not found at {_o.RootCertificatePath}. See docs/runbooks/device-ca.md.");
        var key = new KeyRef(KeyPurpose.PlatformRootCa);
        var gen = new KmsSignatureGenerator(_kms, key, Spki(key));
        var name = new X500DistinguishedName("CN=Devisafe Everywhere Platform Root CA (DEV), O=Devisafe Everywhere");
        var req = new CertificateRequest(name, gen.PublicKey, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 1, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(gen.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        var cert = req.Create(name, gen, now.AddDays(-1), now.AddYears(15), RandomNumberGenerator.GetBytes(16));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_o.RootCertificatePath))!);
        File.WriteAllText(_o.RootCertificatePath, cert.ExportCertificatePem());
        return cert;
    }

    private byte[] Spki(KeyRef key) => Convert.FromBase64String(_kms.GetPublicKeysAsync(key).GetAwaiter().GetResult()[0].PublicKeySpkiBase64);

    /// <summary>The tenant's intermediate, created and stored on first use (tenant creation calls this too).</summary>
    public async Task<X509Certificate2> TenantCaAsync(Guid tenantId, ITenants tenants, CancellationToken ct = default)
    {
        if (_intermediates.TryGetValue(tenantId, out var cached)) return cached;
        var t = await tenants.GetAsync(tenantId, ct) ?? throw new InvalidOperationException("Unknown tenant.");
        if (t.DeviceCaCertificatePem is null)
        {
            await tenants.SetDeviceCaAsync(tenantId, CreateIntermediate(t).ExportCertificatePem(), ct); // only fills an empty slot
            t = (await tenants.GetAsync(tenantId, ct))!;
        }
        return _intermediates.GetOrAdd(tenantId, Load(t.DeviceCaCertificatePem!));
    }

    private X509Certificate2 CreateIntermediate(TenantInfo t)
    {
        var key = KeyRef.Tenant(KeyPurpose.DeviceCa, t.Id);
        var pub = new KmsSignatureGenerator(_kms, key, Spki(key)).PublicKey;
        var name = new X500DistinguishedName($"CN=Devisafe Everywhere Device CA {t.Slug}, O={TenantPrefix}{t.Id}");
        var req = new CertificateRequest(name, pub, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(pub, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Root, true, false));
        var rootGen = new KmsSignatureGenerator(_kms, new KeyRef(KeyPurpose.PlatformRootCa), Root.PublicKey.ExportSubjectPublicKeyInfo());
        var now = DateTimeOffset.UtcNow;
        return req.Create(Root.SubjectName, rootGen, now.AddDays(-1), Min(now.AddYears(5), Root.NotAfter), RandomNumberGenerator.GetBytes(16));
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>Validates the CSR (signature, key type) and issues a client certificate bound to the device id and its tenant.</summary>
    public async Task<X509Certificate2> IssueAsync(Guid tenantId, Guid deviceId, string csrPem, DateTimeOffset now, ITenants tenants, CancellationToken ct = default)
    {
        CertificateRequest csr;
        try
        {
            csr = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default);
        }
        catch (CryptographicException e)
        {
            throw new CsrRejectedException("CSR is malformed or its signature is invalid.", e);
        }
        EnsureAcceptableKey(csr.PublicKey);

        var ca = await TenantCaAsync(tenantId, tenants, ct);
        var gen = new KmsSignatureGenerator(_kms, KeyRef.Tenant(KeyPurpose.DeviceCa, tenantId), ca.PublicKey.ExportSubjectPublicKeyInfo());

        var req = new CertificateRequest(new X500DistinguishedName($"CN={deviceId}, OU=RDC Device, O={TenantPrefix}{tenantId}"), csr.PublicKey, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ClientAuth], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddUri(new Uri($"urn:rdc:device:{deviceId}"));
        san.AddUri(new Uri($"urn:rdc:tenant:{tenantId}"));
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(csr.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

        return req.Create(ca.SubjectName, gen, now.AddMinutes(-5), Min(now.AddDays(_o.ClientCertValidityDays), ca.NotAfter),
            RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>The tenant a certificate claims (subject O=tenant:{id}); a certificate without one is a pre-tenancy RentFoxxy certificate.</summary>
    public static Guid? ClaimedTenant(X509Certificate2 cert)
    {
        foreach (var rdn in cert.SubjectName.EnumerateRelativeDistinguishedNames())
            if (rdn.GetSingleElementType().Value == "2.5.4.10" && rdn.GetSingleElementValue() is { } o && o.StartsWith(TenantPrefix, StringComparison.Ordinal))
                return Guid.TryParse(o[TenantPrefix.Length..], out var g) ? g : Guid.Empty;
        return null;
    }

    /// <summary>
    /// Chain + validity + clientAuth EKU, through the claimed tenant's own intermediate. Returns the tenant on success.
    /// Revocation is the enrollment status in the DB (checked afterwards under that tenant's RLS scope).
    /// </summary>
    public async Task<(Guid? TenantId, string? Reason)> ValidateAsync(X509Certificate2 cert, DateTimeOffset now, ITenants tenants, CancellationToken ct = default)
    {
        var claimed = ClaimedTenant(cert);
        if (claimed is null)
        {
            if (_legacy.Value is not { } legacy) return (null, "chain_invalid:no_tenant");
            return Chain(cert, now, legacy, null, out var r) ? (TenantContext.RentFoxxyTenantId, null) : (null, $"chain_invalid:{r}");
        }
        var t = claimed == Guid.Empty ? null : await tenants.GetAsync(claimed.Value, ct);
        if (t?.DeviceCaCertificatePem is null || t.IsPlatform) return (null, "chain_invalid:unknown_tenant");
        var ca = await TenantCaAsync(t.Id, tenants, ct);
        return Chain(cert, now, Root, ca, out var reason) ? (t.Id, null) : (null, $"chain_invalid:{reason}");
    }

    private static bool Chain(X509Certificate2 cert, DateTimeOffset now, X509Certificate2 root, X509Certificate2? intermediate, out string? reason)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        if (intermediate is not null) chain.ChainPolicy.ExtraStore.Add(intermediate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.VerificationTimeIgnored = false;
        chain.ChainPolicy.ApplicationPolicy.Add(ClientAuth);
        if (!chain.Build(cert))
        {
            reason = string.Join(",", chain.ChainStatus.Select(s => s.Status.ToString()));
            return false;
        }
        // The issuer must be exactly the claimed tenant's intermediate, not some other tenant's under the same root.
        if (intermediate is not null && (chain.ChainElements.Count != 3 || chain.ChainElements[1].Certificate.Thumbprint != intermediate.Thumbprint))
        {
            reason = "wrong_tenant_issuer";
            return false;
        }
        reason = null;
        return true;
    }

    /// <summary>TPM 2.0 (Platform Crypto Provider) supports ECDSA P-256 and RSA 2048; accept exactly those families.</summary>
    private static void EnsureAcceptableKey(PublicKey key)
    {
        using var ec = key.GetECDsaPublicKey();
        if (ec is not null)
        {
            if (ec.KeySize != 256) throw new CsrRejectedException("ECDSA keys must be P-256.");
            return;
        }
        using var rsa = key.GetRSAPublicKey();
        if (rsa is not null)
        {
            if (rsa.KeySize < 2048) throw new CsrRejectedException("RSA keys must be at least 2048 bits.");
            return;
        }
        throw new CsrRejectedException("Unsupported key type; use ECDSA P-256 or RSA 2048+.");
    }

    public static string Thumbprint(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();

    private static X509Certificate2 Load(string pem) =>
        PemEncoding.TryFind(pem, out var f)
            ? X509CertificateLoader.LoadCertificate(Convert.FromBase64String(pem[f.Base64Data]))
            : throw new InvalidOperationException("Invalid CA PEM");
}

public sealed class CsrRejectedException(string message, Exception? inner = null) : Exception(message, inner);
