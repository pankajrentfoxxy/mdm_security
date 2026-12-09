using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// The device's private key. TPM 2.0 via the Microsoft Platform Crypto Provider when available (non-exportable by hardware),
/// else a non-exportable CNG key in the software KSP (machine keys are DPAPI-protected at rest). The key never leaves this class.
/// </summary>
internal static class DeviceKey
{
    private static readonly CngProvider Tpm = new("Microsoft Platform Crypto Provider");

    /// <param name="machineScope">true for the service (LocalSystem, machine key store); false only for the dev user-scope mode.</param>
    public static (ECDsaCng Key, KeyProtection Protection) Create(string name, bool machineScope)
    {
        var options = machineScope ? CngKeyCreationOptions.MachineKey | CngKeyCreationOptions.OverwriteExistingKey : CngKeyCreationOptions.OverwriteExistingKey;
        try
        {
            var tpm = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
            {
                Provider = Tpm, KeyCreationOptions = options, ExportPolicy = CngExportPolicies.None,
            });
            return (new ECDsaCng(tpm), KeyProtection.Tpm);
        }
        catch (CryptographicException)
        {
            // No TPM, TPM 1.2, or TPM not ready: software key, recorded as software_dpapi so the fleet view shows it.
            var sw = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
            {
                Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider, KeyCreationOptions = options, ExportPolicy = CngExportPolicies.None,
            });
            return (new ECDsaCng(sw), KeyProtection.SoftwareDpapi);
        }
    }

    public static ECDsaCng Open(string name, KeyProtection protection, bool machineScope) =>
        new(CngKey.Open(name, protection == KeyProtection.Tpm ? Tpm : CngProvider.MicrosoftSoftwareKeyStorageProvider,
            machineScope ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.None));

    public static bool TpmAvailable()
    {
        // The Platform Crypto Provider rejects ephemeral keys (NTE_BAD_FLAGS), so probe with a named key and delete it.
        try
        {
            using var probe = CngKey.Create(CngAlgorithm.ECDsaP256, $"rdc-tpm-probe-{Guid.NewGuid():N}",
                new CngKeyCreationParameters { Provider = Tpm, KeyCreationOptions = CngKeyCreationOptions.OverwriteExistingKey });
            probe.Delete();
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static string Csr(ECDsa key) =>
        new CertificateRequest("CN=rdc-agent", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();

    /// <summary>Pairs the issued certificate with the persisted key and stores it, so TLS can present it after restarts.</summary>
    public static X509Certificate2 Install(string certPem, ECDsa key, bool machineScope)
    {
        using var pub = X509Certificate2.CreateFromPem(certPem);
        var withKey = pub.CopyWithPrivateKey(key);
        using var store = new X509Store(StoreName.My, machineScope ? StoreLocation.LocalMachine : StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(withKey);
        return withKey;
    }

    public static X509Certificate2? Find(string sha256Thumbprint, bool machineScope)
    {
        using var store = new X509Store(StoreName.My, machineScope ? StoreLocation.LocalMachine : StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.FirstOrDefault(c =>
            string.Equals(c.GetCertHashString(HashAlgorithmName.SHA256), sha256Thumbprint, StringComparison.OrdinalIgnoreCase) && c.HasPrivateKey);
    }

    public static void Remove(string sha256Thumbprint, bool machineScope)
    {
        using var store = new X509Store(StoreName.My, machineScope ? StoreLocation.LocalMachine : StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        foreach (var c in store.Certificates.Where(c => string.Equals(c.GetCertHashString(HashAlgorithmName.SHA256), sha256Thumbprint, StringComparison.OrdinalIgnoreCase)))
            store.Remove(c);
    }
}
