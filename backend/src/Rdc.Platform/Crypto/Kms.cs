using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Rdc.Platform.Crypto;

public sealed record PublicKeyInfo(string KeyId, string Algorithm, string PublicKeySpkiBase64, DateTimeOffset NotBefore, DateTimeOffset? NotAfter);

/// <summary>
/// Signing keys live in a KMS/HSM (D5). Production providers (Azure Key Vault, AWS KMS) implement this;
/// RDC never sees private key material. Algorithm: ECDSA P-256 / SHA-256 (ADR-0003).
/// </summary>
public interface IKms
{
    string CurrentKeyId { get; }
    Task<byte[]> SignAsync(byte[] data, CancellationToken ct = default);
    Task<IReadOnlyList<PublicKeyInfo>> GetPublicKeysAsync(CancellationToken ct = default);
}

public sealed class DevKmsOptions
{
    public string KeyPath { get; set; } = ".local/dev-kms-key.json";
    public string KeyId { get; set; } = "rdc-dev-1";
}

/// <summary>
/// Local development stub. Generates a throwaway key under .local/ (gitignored).
/// Refuses to start in Production (enforced at registration in Rdc.Api).
/// </summary>
public sealed class DevKms : IKms, IDisposable
{
    private readonly ECDsa _key;
    private readonly DateTimeOffset _created;
    public string CurrentKeyId { get; }

    public DevKms(IOptions<DevKmsOptions> options)
    {
        var o = options.Value;
        CurrentKeyId = o.KeyId;
        _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(o.KeyPath))
        {
            var stored = JsonSerializer.Deserialize<StoredKey>(File.ReadAllText(o.KeyPath))!;
            _key.ImportPkcs8PrivateKey(Convert.FromBase64String(stored.Pkcs8), out _);
            _created = stored.Created;
        }
        else
        {
            _created = DateTimeOffset.UtcNow;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.KeyPath))!);
            File.WriteAllText(o.KeyPath, JsonSerializer.Serialize(new StoredKey(Convert.ToBase64String(_key.ExportPkcs8PrivateKey()), _created)));
        }
    }

    public Task<byte[]> SignAsync(byte[] data, CancellationToken ct = default) =>
        Task.FromResult(_key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    public Task<IReadOnlyList<PublicKeyInfo>> GetPublicKeysAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PublicKeyInfo>>(
            [new PublicKeyInfo(CurrentKeyId, "ES256", Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo()), _created, null)]);

    public void Dispose() => _key.Dispose();

    private sealed record StoredKey(string Pkcs8, DateTimeOffset Created);
}
