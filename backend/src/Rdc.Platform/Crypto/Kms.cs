using Rdc.Platform.Db;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Rdc.Platform.Crypto;

/// <summary>Each purpose is a separate KMS key so one compromise does not cover the others.</summary>
public enum KeyPurpose { CommandSigning, DeviceCa, AuditDigest }

public sealed record PublicKeyInfo(string KeyId, string Algorithm, string PublicKeySpkiBase64, DateTimeOffset NotBefore, DateTimeOffset? NotAfter);

/// <summary>
/// Signing keys live in a KMS/HSM (D5). Production providers (Azure Key Vault, AWS KMS) implement this;
/// RDC never sees private key material. Algorithm: ECDSA P-256 / SHA-256, DER signatures (ADR-0003).
/// </summary>
public interface IKms
{
    string KeyId(KeyPurpose purpose);
    Task<byte[]> SignAsync(KeyPurpose purpose, byte[] data, CancellationToken ct = default);
    Task<IReadOnlyList<PublicKeyInfo>> GetPublicKeysAsync(KeyPurpose purpose, CancellationToken ct = default);
}

public sealed class DevKmsOptions
{
    public string KeyPath { get; set; } = ".local/dev-kms-keys.json";
    public string KeyIdPrefix { get; set; } = "rdc-dev";
}

/// <summary>
/// Local development stub: throwaway keys under .local/ (gitignored). Refuses to run in Production
/// (enforced at registration in Rdc.Api).
/// </summary>
public sealed class DevKms : IKms, IDisposable
{
    private readonly Dictionary<KeyPurpose, (ECDsa Key, DateTimeOffset Created)> _keys = [];
    private readonly string _prefix;

    public DevKms(IOptions<DevKmsOptions> options)
    {
        var o = options.Value;
        _prefix = o.KeyIdPrefix;
        var stored = File.Exists(o.KeyPath)
            ? JsonSerializer.Deserialize<Dictionary<string, StoredKey>>(File.ReadAllText(o.KeyPath))!
            : [];
        var changed = false;
        foreach (var p in Enum.GetValues<KeyPurpose>())
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            if (stored.TryGetValue(p.ToString(), out var s))
            {
                key.ImportPkcs8PrivateKey(Convert.FromBase64String(s.Pkcs8), out _);
                _keys[p] = (key, s.Created);
            }
            else
            {
                _keys[p] = (key, DateTimeOffset.UtcNow);
                stored[p.ToString()] = new StoredKey(Convert.ToBase64String(key.ExportPkcs8PrivateKey()), _keys[p].Created);
                changed = true;
            }
        }
        if (changed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.KeyPath))!);
            File.WriteAllText(o.KeyPath, JsonSerializer.Serialize(stored));
        }
    }

    public string KeyId(KeyPurpose purpose) => $"{_prefix}-{Snake.ToKebab(purpose)}-1";

    public Task<byte[]> SignAsync(KeyPurpose purpose, byte[] data, CancellationToken ct = default) =>
        Task.FromResult(_keys[purpose].Key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    public Task<IReadOnlyList<PublicKeyInfo>> GetPublicKeysAsync(KeyPurpose purpose, CancellationToken ct = default)
    {
        var (key, created) = _keys[purpose];
        return Task.FromResult<IReadOnlyList<PublicKeyInfo>>(
            [new PublicKeyInfo(KeyId(purpose), "ES256", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), created, null)]);
    }

    public void Dispose()
    {
        foreach (var (k, _) in _keys.Values) k.Dispose();
    }

    private sealed record StoredKey(string Pkcs8, DateTimeOffset Created);
}

/// <summary>
/// Lets .NET certificate APIs sign with a KMS-held ECDSA P-256 key (device CA). The private key never leaves the KMS.
/// </summary>
public sealed class KmsSignatureGenerator : X509SignatureGenerator
{
    private readonly IKms _kms;
    private readonly KeyPurpose _purpose;
    private readonly X509SignatureGenerator _publicOnly;
    private readonly ECDsa _publicKey;

    public KmsSignatureGenerator(IKms kms, KeyPurpose purpose, byte[] publicKeySpki)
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
