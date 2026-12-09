using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Rdc.Agent.Core;

namespace Rdc.Agent.Core.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _dir = Directory.CreateTempSubdirectory("rdc-upd-").FullName;
    private IReadOnlyList<SigningKey> Keys => [new("upd-1", "ES256", Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo()), DateTimeOffset.MinValue, null)];

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(_dir, true);
    }

    private JsonObject Manifest(string version, byte[] pkg, string kind = "upgrade", string? downgradeFrom = null)
    {
        var m = new JsonObject
        {
            ["kind"] = kind, ["release_id"] = Guid.NewGuid().ToString(), ["version"] = version,
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(pkg)), ["size_bytes"] = pkg.LongLength, ["issued_at"] = "2026-12-01T00:00:00Z",
            ["key_id"] = "upd-1",
        };
        if (downgradeFrom is not null) m["downgrade_from"] = downgradeFrom;
        return AgentMessages.Sign(m, d => _key.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    [Fact]
    public void Only_pinned_keys_newer_versions_and_targeted_rollbacks_are_accepted()
    {
        byte[] pkg = [1, 2, 3];
        Assert.NotNull(UpdateVerifier.Check(Manifest("1.1.0", pkg), Keys, "1.0.0").Manifest);
        Assert.Equal("no_update_keys", UpdateVerifier.Check(Manifest("1.1.0", pkg), null, "1.0.0").Reason);
        Assert.Equal("not_newer", UpdateVerifier.Check(Manifest("1.0.0", pkg), Keys, "1.0.0").Reason);
        var tampered = Manifest("1.1.0", pkg);
        tampered["sha256"] = new string('0', 64);
        Assert.Equal("bad_signature", UpdateVerifier.Check(tampered, Keys, "1.0.0").Reason);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal("bad_signature", UpdateVerifier.Check(Manifest("1.1.0", pkg), [Keys[0] with { PublicKeySpki = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo()) }], "1.0.0").Reason);
        // A rollback manifest works only on the version it was issued for.
        Assert.NotNull(UpdateVerifier.Check(Manifest("1.0.0", pkg, "rollback", "1.1.0"), Keys, "1.1.0").Manifest);
        Assert.Equal("rollback_not_for_this_version", UpdateVerifier.Check(Manifest("1.0.0", pkg, "rollback", "1.1.0"), Keys, "1.2.0").Reason);
        Assert.Equal("not_newer", UpdateVerifier.Check(Manifest("1.0.0", pkg), Keys, "1.1.0").Reason); // an old upgrade manifest cannot downgrade
    }

    private sealed class FakeInstaller(Func<string, int> install, Func<string, bool> healthyAfter) : IInstaller
    {
        public List<string> Installed { get; } = [];
        private string? _last;
        public int Install(string packagePath) { Installed.Add(Path.GetFileName(packagePath)); _last = packagePath; return install(packagePath); }
        public bool Healthy(DateTimeOffset since) => healthyAfter(Path.GetFileName(_last!));
    }

    private (UpdateManifest M, string New, string Good) Packages()
    {
        var bytes = Encoding.ASCII.GetBytes("new build");
        var path = Path.Combine(_dir, "new.msi");
        File.WriteAllBytes(path, bytes);
        var good = Path.Combine(_dir, "last-good.msi");
        File.WriteAllBytes(good, [9]);
        return (UpdateVerifier.Check(Manifest("1.1.0", bytes), Keys, "1.0.0").Manifest!, path, good);
    }

    [Fact]
    public void A_broken_update_rolls_back_to_the_last_good_package()
    {
        var (m, pkg, good) = Packages();
        var installer = new FakeInstaller(_ => 0, name => name == "last-good.msi"); // new build never becomes healthy
        var r = UpdateRunner.Apply(installer, m, pkg, good, "1.0.0", TimeProvider.System);
        Assert.Equal("rolled_back", r.Outcome);
        Assert.Equal(["new.msi", "last-good.msi"], installer.Installed);
    }

    [Fact]
    public void Healthy_updates_install_and_failures_without_a_previous_package_are_reported()
    {
        var (m, pkg, good) = Packages();
        Assert.Equal("installed", UpdateRunner.Apply(new FakeInstaller(_ => 0, _ => true), m, pkg, good, "1.0.0", TimeProvider.System).Outcome);
        var failed = UpdateRunner.Apply(new FakeInstaller(_ => 1603, _ => true), m, pkg, null, "1.0.0", TimeProvider.System);
        Assert.Equal("failed", failed.Outcome);
        Assert.Contains("1603", failed.Detail);
        File.WriteAllText(pkg, "swapped on disk");
        var never = new FakeInstaller(_ => 0, _ => true);
        Assert.Equal("package hash mismatch", UpdateRunner.Apply(never, m, pkg, good, "1.0.0", TimeProvider.System).Detail);
        Assert.Empty(never.Installed);
    }

    [Fact]
    public void Tamper_events_validate_against_the_shared_schema_and_survive_on_disk()
    {
        var e = TamperEvents.Create(Guid.NewGuid(), "service_stopped", "scm_stop", DateTimeOffset.UtcNow,
            d => _key.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        Assert.True(CommandValidator.VerifySignature(e, Keys[0]));
        var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "security-event.v1.schema.json")),
            new BuildOptions { SchemaRegistry = new SchemaRegistry() });
        Assert.True(schema.Evaluate(JsonSerializer.SerializeToElement(e), new EvaluationOptions { RequireFormatValidation = true }).IsValid);
        var q = new PendingEvents(Path.Combine(_dir, "pending.json"));
        q.Add(e);
        Assert.Equal(e["event_id"]!.GetValue<string>(), Assert.Single(new PendingEvents(Path.Combine(_dir, "pending.json")).Load())["event_id"]!.GetValue<string>());
    }
}
