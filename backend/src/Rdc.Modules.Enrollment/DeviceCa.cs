using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Rdc.Platform.Crypto;

namespace Rdc.Modules.Enrollment;

public sealed class DeviceCaOptions
{
    /// <summary>PEM of the RDC device CA certificate. Its key is the KMS DeviceCa key.</summary>
    public string CertificatePath { get; set; } = ".local/rdc-device-ca.pem";
    /// <summary>Dev only: create a self-signed CA from the KMS key if the file is missing. Production CA is created by humans (runbook).</summary>
    public bool DevBootstrap { get; set; }
    public int ClientCertValidityDays { get; set; } = 90;
}

/// <summary>
/// Private CA for device client certificates (RDC-002). The CA private key never leaves the KMS.
/// Issued certs: CN = device id, EKU clientAuth only, SAN URI urn:rdc:device:{id}.
/// </summary>
public sealed class DeviceCa
{
    public static readonly Oid ClientAuth = new("1.3.6.1.5.5.7.3.2");
    private readonly IKms _kms;
    private readonly DeviceCaOptions _o;
    private readonly Lazy<X509Certificate2> _ca;

    public DeviceCa(IKms kms, IOptions<DeviceCaOptions> options)
    {
        _kms = kms;
        _o = options.Value;
        _ca = new Lazy<X509Certificate2>(LoadOrBootstrap);
    }

    public X509Certificate2 Certificate => _ca.Value;
    public string CertificatePem => Certificate.ExportCertificatePem();

    private X509Certificate2 LoadOrBootstrap()
    {
        if (File.Exists(_o.CertificatePath))
            return X509CertificateLoader.LoadCertificate(PemToDer(File.ReadAllText(_o.CertificatePath)));
        if (!_o.DevBootstrap)
            throw new InvalidOperationException($"Device CA certificate not found at {_o.CertificatePath}. See docs/runbooks/device-ca.md.");

        var spki = Convert.FromBase64String(_kms.GetPublicKeysAsync(KeyPurpose.DeviceCa).GetAwaiter().GetResult()[0].PublicKeySpkiBase64);
        var gen = new KmsSignatureGenerator(_kms, KeyPurpose.DeviceCa, spki);
        var name = new X500DistinguishedName("CN=RDC Device CA (DEV), O=RentFoxxy");
        var req = new CertificateRequest(name, gen.PublicKey, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(gen.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        var cert = req.Create(name, gen, now.AddDays(-1), now.AddYears(10), RandomNumberGenerator.GetBytes(16));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_o.CertificatePath))!);
        File.WriteAllText(_o.CertificatePath, cert.ExportCertificatePem());
        return cert;
    }

    /// <summary>Validates the CSR (signature, key type) and issues a client certificate bound to the device id.</summary>
    public X509Certificate2 Issue(Guid deviceId, string csrPem, DateTimeOffset now)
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

        var ca = Certificate;
        var caSpki = ca.PublicKey.ExportSubjectPublicKeyInfo();
        var gen = new KmsSignatureGenerator(_kms, KeyPurpose.DeviceCa, caSpki);

        var req = new CertificateRequest(new X500DistinguishedName($"CN={deviceId}, OU=RDC Device, O=RentFoxxy"), csr.PublicKey, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ClientAuth], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddUri(new Uri($"urn:rdc:device:{deviceId}"));
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(csr.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

        var notAfter = now.AddDays(_o.ClientCertValidityDays);
        if (notAfter > ca.NotAfter) notAfter = ca.NotAfter;
        return req.Create(ca.SubjectName, gen, now.AddMinutes(-5), notAfter, RandomNumberGenerator.GetBytes(16));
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

    /// <summary>Chain to this CA, in validity, with clientAuth EKU. Revocation is the enrollment status in the DB.</summary>
    public bool Validates(X509Certificate2 cert, DateTimeOffset now, out string? reason)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(Certificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.VerificationTimeIgnored = false;
        chain.ChainPolicy.ApplicationPolicy.Add(ClientAuth);
        if (chain.Build(cert))
        {
            reason = null;
            return true;
        }
        reason = string.Join(",", chain.ChainStatus.Select(s => s.Status.ToString()));
        return false;
    }

    public static string Thumbprint(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();

    private static byte[] PemToDer(string pem) =>
        PemEncoding.TryFind(pem, out var f) ? Convert.FromBase64String(pem[f.Base64Data]) : throw new InvalidOperationException("Invalid CA PEM");
}

public sealed class CsrRejectedException(string message, Exception? inner = null) : Exception(message, inner);
