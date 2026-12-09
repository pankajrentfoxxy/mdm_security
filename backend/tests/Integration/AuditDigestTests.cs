using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Modules.Audit;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;

namespace Rdc.IntegrationTests;

public class AuditDigestTests(RdcFixture f)
{
    [Fact]
    public async Task Nightly_job_mirrors_the_day_and_writes_a_kms_signed_digest()
    {
        await using (var scope = f.TenantScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            await scope.ServiceProvider.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry("test.digest", "test", "1"));
            await tx.CommitAsync();
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var signed = await f.Factory.Services.GetRequiredService<AuditDigestJob>().RunForDayAsync(RdcFixture.RentFoxxy, today, CancellationToken.None);

        var prefix = $"tenants/{RdcFixture.RentFoxxy}/audit/{today:yyyy/MM/dd}";
        Assert.True(f.Store.Objects.ContainsKey($"{prefix}/digest.json"));
        var ndjson = Encoding.UTF8.GetString(f.Store.Objects[$"{prefix}/events.ndjson"]);
        Assert.Contains("\"action\":\"test.digest\"", ndjson, StringComparison.Ordinal);

        var digest = signed["digest"]!.AsObject();
        Assert.True(digest["chain_verified"]!.GetValue<bool>());

        // Anyone holding the published public key can verify the digest offline.
        var key = (await f.Factory.Services.GetRequiredService<IKms>().GetPublicKeysAsync(KeyPurpose.AuditDigest)).Single();
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key.PublicKeySpkiBase64), out _);
        var payload = Encoding.UTF8.GetBytes(Jcs.Canonicalize(digest.ToJsonString()));
        Assert.True(ecdsa.VerifyData(payload, Convert.FromBase64String(signed["signature"]!.GetValue<string>()),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

        // WORM: the same day cannot be overwritten.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Factory.Services.GetRequiredService<AuditDigestJob>().RunForDayAsync(RdcFixture.RentFoxxy, today, CancellationToken.None));
    }
}
