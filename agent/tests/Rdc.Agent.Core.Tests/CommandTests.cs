using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Microsoft.Extensions.Time.Testing;
using Rdc.Platform.Crypto;

namespace Rdc.Agent.Core.Tests;

/// <summary>Agent-side command validation (spec "Agent validation"), at-most-once execution and signed acks.</summary>
public sealed class CommandTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _clock = new(T0);
    private readonly ECDsa _backendKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _dir = Directory.CreateTempSubdirectory("rdc-agent-test").FullName;
    private readonly Guid _device = Guid.NewGuid();
    private const string Thumb = "ab12cd34";
    private readonly CommandJournal _journal;
    private readonly CommandValidator _validator;

    public CommandTests()
    {
        _journal = new CommandJournal(Path.Combine(_dir, "journal.json"), _clock);
        _validator = new CommandValidator([Pinned("k1", _backendKey)], _device, Thumb, _journal, _clock);
    }

    public void Dispose()
    {
        _backendKey.Dispose();
        _deviceKey.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static SigningKey Pinned(string id, ECDsa k, DateTimeOffset? notBefore = null) =>
        new(id, "ES256", Convert.ToBase64String(k.ExportSubjectPublicKeyInfo()), notBefore ?? T0.AddDays(-1), null);

    private static string Wire(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    private JsonObject Envelope(Action<JsonObject>? tweak = null, ECDsa? signer = null, string keyId = "k1")
    {
        var e = new JsonObject
        {
            ["command_id"] = Guid.NewGuid().ToString(), ["correlation_id"] = Guid.NewGuid().ToString(), ["device_id"] = _device.ToString(),
            ["cert_thumbprint"] = Thumb.ToUpperInvariant(), ["type"] = "session_lock", ["payload"] = new JsonObject(), ["policy_version"] = 3,
            ["issued_at"] = Wire(_clock.GetUtcNow()), ["expires_at"] = Wire(_clock.GetUtcNow().AddHours(24)),
            ["nonce"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)), ["key_id"] = keyId,
        };
        tweak?.Invoke(e);
        var sig = (signer ?? _backendKey).SignData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(e.ToJsonString())), HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
        e["signature"] = Convert.ToBase64String(sig);
        return e;
    }

    private Rejection Check(JsonObject e, int? applied = 3) => _validator.Validate(e, applied).Rejection;

    [Fact]
    public void Valid_envelope_is_accepted()
    {
        var v = _validator.Validate(Envelope(), 3);
        Assert.True(v.Accepted, v.Reason);
        Assert.Equal("session_lock", v.Command!.Type);
    }

    [Fact]
    public void Tampered_unsigned_or_unknown_key_envelopes_are_signature_mismatches()
    {
        var tampered = Envelope();
        tampered["type"] = "refresh_inventory"; // changed after signing
        Assert.Equal(Rejection.SignatureMismatch, Check(tampered));

        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(Rejection.SignatureMismatch, Check(Envelope(signer: attacker)));
        Assert.Equal(Rejection.SignatureMismatch, Check(Envelope(keyId: "k-unknown")));

        var unsigned = Envelope();
        unsigned.Remove("signature");
        Assert.Equal(Rejection.SignatureMismatch, Check(unsigned));

        var garbage = Envelope();
        garbage["signature"] = "not base64!";
        Assert.Equal(Rejection.SignatureMismatch, Check(garbage));
    }

    [Fact]
    public void Key_not_yet_valid_is_refused()
    {
        var v = new CommandValidator([Pinned("k1", _backendKey, notBefore: T0.AddDays(1))], _device, Thumb, _journal, _clock);
        Assert.Equal(Rejection.SignatureMismatch, v.Validate(Envelope(), 3).Rejection);
    }

    [Fact]
    public void Command_for_another_device_or_certificate_is_refused()
    {
        Assert.Equal(Rejection.WrongDeviceRejected, Check(Envelope(e => e["device_id"] = Guid.NewGuid().ToString())));
        Assert.Equal(Rejection.WrongDeviceRejected, Check(Envelope(e => e["cert_thumbprint"] = "ffff")));
    }

    [Fact]
    public void Expired_command_is_refused()
    {
        Assert.Equal(Rejection.ExpiredRejected, Check(Envelope(e => e["expires_at"] = Wire(T0.AddSeconds(-1)))));
        var e = Envelope();
        _clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(Rejection.ExpiredRejected, Check(e));
    }

    [Fact]
    public void Issued_more_than_five_minutes_in_the_future_is_clock_skew()
    {
        Assert.Equal(Rejection.ClockSkew, Check(Envelope(e => e["issued_at"] = Wire(T0.AddMinutes(6)))));
        Assert.Equal(Rejection.None, Check(Envelope(e => e["issued_at"] = Wire(T0.AddMinutes(4)))));
    }

    [Fact]
    public void Replayed_command_id_or_nonce_is_refused_even_after_restart()
    {
        var e = Envelope();
        var v = _validator.Validate(e, 3);
        _journal.Put(new CommandJournal.Entry(v.Command!.CommandId, v.Command.Nonce, v.Command.ExpiresAt, CommandJournal.Status.Done, null, true));
        Assert.Equal(Rejection.ReplayRejected, Check(e));

        var sameNonce = Envelope(x => x["nonce"] = v.Command.Nonce);
        Assert.Equal(Rejection.ReplayRejected, Check(sameNonce));

        var reloaded = new CommandValidator([Pinned("k1", _backendKey)], _device, Thumb,
            new CommandJournal(Path.Combine(_dir, "journal.json"), _clock), _clock);
        Assert.Equal(Rejection.ReplayRejected, reloaded.Validate(e, 3).Rejection);
    }

    [Fact]
    public void Unknown_type_and_older_policy_version_are_refused()
    {
        Assert.Equal(Rejection.UnknownTypeRejected, Check(Envelope(e => e["type"] = "wipe_device")));
        Assert.Equal(Rejection.UnknownTypeRejected, Check(Envelope(e => e["type"] = "run_script")));
        Assert.Equal(Rejection.StalePolicyRejected, Check(Envelope(e => e["policy_version"] = 2), applied: 3));
        Assert.Equal(Rejection.None, Check(Envelope(e => e["policy_version"] = 4), applied: 3));
        Assert.Equal(Rejection.None, Check(Envelope(), applied: null));
    }

    // ---------- processor ----------

    private sealed class FakeBackend : HttpMessageHandler
    {
        public List<(string Path, JsonObject? Body)> Calls { get; } = [];
        public HttpStatusCode ReceiptStatus { get; set; } = HttpStatusCode.OK;
        public bool Offline { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Offline) throw new HttpRequestException("offline");
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))?.AsObject();
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((path, body));
            var status = path.EndsWith("/receipt", StringComparison.Ordinal) ? ReceiptStatus : HttpStatusCode.OK;
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(status == HttpStatusCode.OK ? "{}" : """{"code":"command_not_deliverable"}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    private (CommandProcessor P, FakeBackend B, List<Guid> Executed) Processor()
    {
        var backend = new FakeBackend();
        var executed = new List<Guid>();
        var api = new RdcClient(new HttpClient(backend) { BaseAddress = new Uri("https://rdc.test/") });
        var p = new CommandProcessor(api, _validator, _journal, _device,
            d => _deviceKey.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
            (c, _) => { executed.Add(c.CommandId); return Task.FromResult(ExecutionResult.Ok); }, _clock);
        return (p, backend, executed);
    }

    [Fact]
    public async Task Command_executes_once_after_a_signed_receipt_and_a_replay_is_reported()
    {
        var (p, backend, executed) = Processor();
        var e = Envelope();
        await p.ProcessAsync([e], 3, CancellationToken.None);
        await p.ProcessAsync([e], 3, CancellationToken.None); // replayed

        Assert.Single(executed);
        var paths = backend.Calls.Select(c => c.Path.Split('/')[^1]).ToArray();
        Assert.Equal(["receipt", "result", "security-events"], paths);
        Assert.Equal("replay_rejected", backend.Calls[2].Body!["type"]!.GetValue<string>());

        // Every message is signed by the device key over JCS of the rest.
        using var pub = ECDsa.Create();
        pub.ImportSubjectPublicKeyInfo(_deviceKey.ExportSubjectPublicKeyInfo(), out _);
        foreach (var (_, body) in backend.Calls)
        {
            var copy = body!.DeepClone().AsObject();
            var sig = Convert.FromBase64String(copy["signature"]!.GetValue<string>());
            copy.Remove("signature");
            Assert.True(pub.VerifyData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(copy.ToJsonString())), sig, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));
        }
    }

    [Fact]
    public async Task Receipt_refused_by_the_backend_means_the_command_never_executes()
    {
        var (p, backend, executed) = Processor();
        backend.ReceiptStatus = HttpStatusCode.Conflict; // cancelled or expired server-side
        await p.ProcessAsync([Envelope()], 3, CancellationToken.None);
        Assert.Empty(executed);
        Assert.DoesNotContain(backend.Calls, c => c.Path.EndsWith("/result", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Result_is_resent_after_an_outage_without_executing_again()
    {
        var (p, backend, executed) = Processor();
        var e = Envelope();
        var handlerCalls = 0;
        var api = new RdcClient(new HttpClient(new FlakyAfterReceipt(backend, () => ++handlerCalls)) { BaseAddress = new Uri("https://rdc.test/") });
        var flaky = new CommandProcessor(api, _validator, _journal, _device,
            d => _deviceKey.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
            (c, _) => { executed.Add(c.CommandId); return Task.FromResult(ExecutionResult.Ok); }, _clock);
        await Assert.ThrowsAsync<HttpRequestException>(() => flaky.ProcessAsync([e], 3, CancellationToken.None));
        Assert.Single(executed);
        Assert.Single(_journal.UnackedResults());

        await p.ResendResultsAsync(CancellationToken.None); // back online
        Assert.Single(executed);
        Assert.Empty(_journal.UnackedResults());
        Assert.Contains(backend.Calls, c => c.Path.EndsWith("/result", StringComparison.Ordinal));
    }

    /// <summary>Lets the receipt through, then the network drops.</summary>
    private sealed class FlakyAfterReceipt(FakeBackend inner, Func<int> count) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            count() == 1 ? base.SendAsync(request, ct) : throw new HttpRequestException("offline");
    }

    [Fact]
    public async Task Signed_messages_match_the_shared_protocol_schemas()
    {
        var (p, backend, _) = Processor();
        await p.ProcessAsync([Envelope(), Envelope(e => e["type"] = "format_disk")], 3, CancellationToken.None);
        var schemas = new Dictionary<string, string>
        {
            ["receipt"] = "command-receipt.v1.schema.json", ["result"] = "command-result.v1.schema.json", ["security-events"] = "security-event.v1.schema.json",
        };
        Assert.Equal(3, backend.Calls.Count);
        foreach (var (path, body) in backend.Calls)
        {
            var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", schemas[path.Split('/')[^1]])),
                new BuildOptions { SchemaRegistry = new SchemaRegistry() });
            var r = schema.Evaluate(JsonSerializer.SerializeToElement(body), new EvaluationOptions { RequireFormatValidation = true, OutputFormat = OutputFormat.List });
            Assert.True(r.IsValid, $"{path}: {body}");
        }
    }

    [Fact]
    public void Notice_results_and_dismissals_are_signed_and_match_the_shared_schemas()
    {
        Assert.Contains("show_notice", CommandValidator.KnownTypes);
        byte[] Sign(byte[] d) => _deviceKey.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var id = Guid.NewGuid();
        var result = AgentMessages.Result(id, _device, ExecutionResult.Ok with { ShownAt = T0 }, T0.AddSeconds(1), Sign);
        Assert.Equal("2026-12-09T10:00:00.000Z", result["shown_at"]!.GetValue<string>());
        var dismissed = AgentMessages.NoticeDismissed(id, _device, T0.AddMinutes(2), Sign);
        foreach (var (file, body) in new[] { ("command-result.v1.schema.json", result), ("notice-dismissed.v1.schema.json", dismissed) })
        {
            var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", file)),
                new BuildOptions { SchemaRegistry = new SchemaRegistry() });
            Assert.True(schema.Evaluate(JsonSerializer.SerializeToElement(body), new EvaluationOptions { RequireFormatValidation = true }).IsValid, file);
            var unsigned = body.DeepClone().AsObject();
            var sig = Convert.FromBase64String(unsigned["signature"]!.GetValue<string>());
            unsigned.Remove("signature");
            Assert.True(_deviceKey.VerifyData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(unsigned.ToJsonString())), sig, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));
        }
        // A result without shown_at keeps its old shape (lock, refresh, …).
        Assert.False(AgentMessages.Result(id, _device, ExecutionResult.Ok, T0, Sign).ContainsKey("shown_at"));
    }
}
