using Rdc.Platform.Db;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Rdc.Platform.Crypto;

/// <summary>Each purpose is a separate KMS key so one compromise does not cover the others.</summary>
public enum KeyPurpose
{
    /// <summary>Per tenant (ADR-0016). Tenant #1 keeps the pre-tenancy key so enrolled agents stay valid.</summary>
    CommandSigning,
    /// <summary>Pre-tenancy device CA (tenant #1 legacy certificates only) and, per tenant, the device CA intermediate.</summary>
    DeviceCa,
    /// <summary>Platform: signs daily audit digests.</summary>
    AuditDigest,
    /// <summary>Platform: root of every tenant device CA intermediate.</summary>
    PlatformRootCa,
    /// <summary>Platform: signs access tokens of built-in accounts.</summary>
    AuthTokenSigning,
    /// <summary>Per tenant, symmetric: HKDF root of per-device unlock keys (Vendor Lock, M3).</summary>
    UnlockRoot,
    /// <summary>Per tenant (or platform), symmetric: wraps stored secrets such as TOTP seeds and, later, BIOS passwords.</summary>
    SecretWrap,
    /// <summary>Platform (M2, ADR-0019): signs agent update manifests. Agents receive its public keys at enrollment.</summary>
    UpdateSigning,
    /// <summary>Platform (M3, decision M2-Q2): signs Devisafe wipe certificates. Public keys at /v1/certificate-keys.</summary>
    CertificateSigning,
}

/// <summary>A KMS key: purpose plus owner tenant. <c>TenantId == null</c> means a platform key.</summary>
public readonly record struct KeyRef(KeyPurpose Purpose, Guid? TenantId = null)
{
    public static KeyRef Tenant(KeyPurpose p, Guid tenantId) => new(p, tenantId);
}

public sealed record PublicKeyInfo(string KeyId, string Algorithm, string PublicKeySpkiBase64, DateTimeOffset NotBefore, DateTimeOffset? NotAfter);

/// <summary>
/// Keys live in a KMS/HSM (D5). Production providers (Azure Key Vault Managed HSM, AWS KMS) implement this;
/// RDC never sees private key material. Asymmetric: ECDSA P-256 / SHA-256, DER signatures (ADR-0003).
/// Symmetric keys are used only through Derive (HKDF) and Encrypt/Decrypt (AES-256-GCM).
/// </summary>
public interface IKms
{
    string KeyId(KeyRef key);
    Task<byte[]> SignAsync(KeyRef key, byte[] data, CancellationToken ct = default);
    Task<IReadOnlyList<PublicKeyInfo>> GetPublicKeysAsync(KeyRef key, CancellationToken ct = default);
    /// <summary>HKDF-SHA256 from a symmetric root (UnlockRoot). The root never leaves the KMS in production providers.</summary>
    Task<byte[]> DeriveAsync(KeyRef key, byte[] info, int length, CancellationToken ct = default);
    Task<byte[]> EncryptAsync(KeyRef key, byte[] plaintext, CancellationToken ct = default);
    Task<byte[]> DecryptAsync(KeyRef key, byte[] ciphertext, CancellationToken ct = default);
    /// <summary>Creates a tenant's keys (signing, device CA, unlock root, secret wrap). Idempotent.</summary>
    Task EnsureTenantKeysAsync(Guid tenantId, CancellationToken ct = default);

    // Platform keys (pre-tenancy call sites).
    string KeyId(KeyPurpose purpose) => KeyId(new KeyRef(purpose));
    Task<byte[]> SignAsync(KeyPurpose purpose, byte[] data, CancellationToken ct = default) => SignAsync(new KeyRef(purpose), data, ct);
    Task<IReadOnlyList<PublicKeyInfo>> GetPublicKeysAsync(KeyPurpose purpose, CancellationToken ct = default) => GetPublicKeysAsync(new KeyRef(purpose), ct);
}

public sealed class DevKmsOptions
{
    public string KeyPath { get; set; } = ".local/dev-kms-keys.json";
    public string KeyIdPrefix { get; set; } = "rdc-dev";
}

/// <summary>
/// Local development stub: throwaway keys under .local/ (gitignored), created on first use. Refuses to run in Production
/// (enforced at registration in Rdc.Api).
/// </summary>
public sealed class DevKms : IKms, IDisposable
{
    private static readonly KeyPurpose[] Symmetric = [KeyPurpose.UnlockRoot, KeyPurpose.SecretWrap];
    private static readonly KeyPurpose[] PerTenant = [KeyPurpose.CommandSigning, KeyPurpose.DeviceCa, KeyPurpose.UnlockRoot, KeyPurpose.SecretWrap];
    private readonly Dictionary<string, StoredKey> _stored;
    private readonly Dictionary<string, ECDsa> _ec = [];
    private readonly string _path;
    private readonly string _prefix;
    private readonly Lock _gate = new();

    public DevKms(IOptions<DevKmsOptions> options)
    {
        _path = options.Value.KeyPath;
        _prefix = options.Value.KeyIdPrefix;
        _stored = File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<string, StoredKey>>(File.ReadAllText(_path))! : [];
    }

    // Tenant #1 (RentFoxxy) keeps the pre-tenancy command-signing key: agents enrolled before M1 pinned it.
    private static string Name(KeyRef k) =>
        k.TenantId is null || (k.TenantId == TenantContext.RentFoxxyTenantId && k.Purpose == KeyPurpose.CommandSigning)
            ? k.Purpose.ToString()
            : $"{k.Purpose}:{k.TenantId:N}";

    public string KeyId(KeyRef k) => k.TenantId is null || Name(k) == k.Purpose.ToString()
        ? $"{_prefix}-{Snake.ToKebab(k.Purpose)}-1"
        : $"{_prefix}-{k.TenantId.Value.ToString("N")[..12]}-{Snake.ToKebab(k.Purpose)}-1";

    private StoredKey Get(KeyRef k)
    {
        lock (_gate)
        {
            var name = Name(k);
            if (_stored.TryGetValue(name, out var s)) return s;
            if (Symmetric.Contains(k.Purpose))
                s = new StoredKey(null, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), DateTimeOffset.UtcNow);
            else
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                s = new StoredKey(Convert.ToBase64String(key.ExportPkcs8PrivateKey()), null, DateTimeOffset.UtcNow);
            }
            _stored[name] = s;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_stored));
            return s;
        }
    }

    private ECDsa Ec(KeyRef k)
    {
        var s = Get(k);
        if (s.Pkcs8 is null) throw new InvalidOperationException($"{k.Purpose} is a symmetric key.");
        lock (_gate)
        {
            if (_ec.TryGetValue(Name(k), out var ec)) return ec;
            ec = ECDsa.Create();
            ec.ImportPkcs8PrivateKey(Convert.FromBase64String(s.Pkcs8), out _);
            _ec[Name(k)] = ec;
            return ec;
        }
    }

    private byte[] Secret(KeyRef k) =>
        Get(k).Secret is { } b64 ? Convert.FromBase64String(b64) : throw new InvalidOperationException($"{k.Purpose} is not a symmetric key.");

    public Task<byte[]> SignAsync(KeyRef k, byte[] data, CancellationToken ct = default) =>
        Task.FromResult(Ec(k).SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    public Task<IReadOnlyList<PublicKeyInfo>> GetPublicKeysAsync(KeyRef k, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PublicKeyInfo>>(
            [new PublicKeyInfo(KeyId(k), "ES256", Convert.ToBase64String(Ec(k).ExportSubjectPublicKeyInfo()), Get(k).Created, null)]);

    public Task<byte[]> DeriveAsync(KeyRef k, byte[] info, int length, CancellationToken ct = default) =>
        Task.FromResult(HKDF.DeriveKey(HashAlgorithmName.SHA256, Secret(k), length, salt: [], info: info));

    public Task<byte[]> EncryptAsync(KeyRef k, byte[] plaintext, CancellationToken ct = default)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plaintext.Length];
        using var aes = new AesGcm(Secret(k), 16);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return Task.FromResult<byte[]>([.. nonce, .. tag, .. cipher]);
    }

    public Task<byte[]> DecryptAsync(KeyRef k, byte[] data, CancellationToken ct = default)
    {
        var plain = new byte[data.Length - 28];
        using var aes = new AesGcm(Secret(k), 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain);
        return Task.FromResult(plain);
    }

    public Task EnsureTenantKeysAsync(Guid tenantId, CancellationToken ct = default)
    {
        foreach (var p in PerTenant) Get(KeyRef.Tenant(p, tenantId));
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var k in _ec.Values) k.Dispose();
    }

    private sealed record StoredKey(string? Pkcs8, string? Secret, DateTimeOffset Created);
}

/// <summary>
/// Lets .NET certificate APIs sign with a KMS-held ECDSA P-256 key (device CA). The private key never leaves the KMS.
/// </summary>
public sealed class KmsSignatureGenerator : X509SignatureGenerator
{
    private readonly IKms _kms;
    private readonly KeyRef _purpose;
    private readonly X509SignatureGenerator _publicOnly;
    private readonly ECDsa _publicKey;

    public KmsSignatureGenerator(IKms kms, KeyRef purpose, byte[] publicKeySpki)
    {
        _kms = kms;
        _purpose = purpose;
        _publicKey = ECDsa.Create();
        _publicKey.ImportSubjectPublicKeyInfo(publicKeySpki, out _);
        _publicOnly = CreateForECDsa(_publicKey);
    }

    public override byte[] GetSignatureAlgorithmIdentifier(HashAlgorithmName hashAlgorithm) =>
        _publicOnly.GetSignatureAlgorithmIdentifier(hashAlgorithm);

    // ponytail: X509SignatureGenerator is synchronous, so the KMS call blocks. Issuance is rare (enrollment, renewal).
    public override byte[] SignData(byte[] data, HashAlgorithmName hashAlgorithm) =>
        hashAlgorithm == HashAlgorithmName.SHA256
            ? _kms.SignAsync(_purpose, data).GetAwaiter().GetResult()
            : throw new NotSupportedException("KMS keys sign SHA-256 only");

    protected override PublicKey BuildPublicKey() => _publicOnly.PublicKey;
}
