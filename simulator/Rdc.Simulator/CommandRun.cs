using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rdc.Agent.Core;

/// <summary>Command e2e: long-poll per device through the agent's own CommandProcessor, plus forged-command scenarios.</summary>
internal sealed class CommandRun
{
    private readonly Options _opt;
    private readonly List<SimDevice> _devices;
    private readonly ConcurrentDictionary<Guid, long> _requestedAt = new();
    private readonly ConcurrentBag<double> _receiptSeconds = [];
    private readonly ConcurrentDictionary<Guid, ConcurrentBag<JsonObject>> _seen = new();
    private readonly ConcurrentDictionary<string, int> _rejections = new();
    private readonly Dictionary<Guid, CommandJournal> _journals = [];
    private readonly ConcurrentDictionary<string, int> _errors = new();
    private Task _work = Task.CompletedTask;
    private HttpClient _requester = null!;

    private CommandRun(Options opt, List<SimDevice> devices) => (_opt, _devices) = (opt, devices);

    public static CommandRun Start(Options opt, List<SimDevice> devices, CancellationToken stop)
    {
        var run = new CommandRun(opt, devices);
        run._work = run.RunAsync(stop);
        return run;
    }

    private CommandProcessor Processor(SimDevice d, TimeProvider clock, CommandJournal? journalOverride = null)
    {
        var journal = journalOverride ?? _journals[d.Id];
        var api = new RdcClient(d.Http);
        return new CommandProcessor(api, new CommandValidator(d.SigningKeys, d.Id, d.CertThumbprint, journal, clock), journal, d.Id,
            data => d.Key.SignData(data, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence),
            (c, _) =>
            {
                // The receipt was accepted just before execution: that is the delivery the latency target measures.
                if (_requestedAt.TryRemove(c.CommandId, out var t)) _receiptSeconds.Add(Stopwatch.GetElapsedTime(t).TotalSeconds);
                return Task.FromResult(ExecutionResult.Ok); // refresh_inventory: the sim has nothing to refresh
            }, clock);
    }

    private async Task RunAsync(CancellationToken stop)
    {
        _requester = new HttpClient { BaseAddress = _opt.Admin };
        _requester.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await DevToken.GetAsync(_opt, _opt.Requester));
        var dir = Directory.CreateTempSubdirectory("rdc-sim-journals").FullName;
        foreach (var d in _devices) _journals[d.Id] = new CommandJournal(Path.Combine(dir, $"{d.Id}.json"), TimeProvider.System);

        var polls = _devices.Select(d => Task.Run(async () =>
        {
            var api = new RdcClient(d.Http);
            var processor = Processor(d, TimeProvider.System);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var envelopes = await api.PollCommandsAsync(25, stop);
                    foreach (var e in envelopes) _seen.GetOrAdd(d.Id, _ => []).Add(e.DeepClone().AsObject());
                    foreach (var v in await processor.ProcessAsync(envelopes, null, stop))
                        if (!v.Accepted) _rejections.AddOrUpdate("unexpected:" + v.Rejection, 1, (_, n) => n + 1);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception e) when (e is RdcApiException or HttpRequestException)
                {
                    _errors.AddOrUpdate(e is RdcApiException r ? r.Code : "network", 1, (_, n) => n + 1);
                    try { await Task.Delay(1000, stop); } catch (OperationCanceledException) { break; }
                }
            }
        })).ToList();

        // Requests spread over the first half of the run.
        var spread = TimeSpan.FromMinutes(_opt.Minutes / 2);
        for (var i = 0; i < _opt.Commands && !stop.IsCancellationRequested; i++)
        {
            var d = _devices[Random.Shared.Next(_devices.Count)];
            var t = Stopwatch.GetTimestamp();
            using var req = new HttpRequestMessage(HttpMethod.Post, $"v1/devices/{d.Id}/commands")
            {
                Content = JsonContent.Create(new { type = "refresh_inventory", reason = "simulator command latency run" }),
            };
            req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var resp = await _requester.SendAsync(req, stop);
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(stop);
            if (resp.IsSuccessStatusCode) _requestedAt[body.GetProperty("id").GetGuid()] = t;
            else _errors.AddOrUpdate("request:" + (body.TryGetProperty("code", out var c) ? c.GetString() : ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture)), 1, (_, n) => n + 1);
            try { await Task.Delay(spread / Math.Max(1, _opt.Commands), stop); } catch (OperationCanceledException) { break; }
        }
        await Task.WhenAll(polls);
    }

    /// <summary>Forged deliveries using real signed envelopes. Each must be refused and reported as a signed security event.</summary>
    private async Task<Dictionary<string, Rejection>> ForgedScenariosAsync()
    {
        var (owner, env) = _seen.SelectMany(kv => kv.Value.Select(e => (kv.Key, e))).First();
        var a = _devices.Single(d => d.Id == owner);
        var b = _devices.First(d => d.Id != owner);
        var tampered = env.DeepClone().AsObject();
        tampered["type"] = "session_lock";
        var unknown = env.DeepClone().AsObject();
        unknown["type"] = "run_script"; // the backend cannot sign this; a forger's copy fails the signature first
        var future = new ShiftedClock(TimeSpan.FromDays(8)); // past any expiry

        async Task<Rejection> Feed(SimDevice d, JsonObject e, TimeProvider clock, CommandJournal? journal = null) =>
            (await Processor(d, clock, journal).ProcessAsync([e.DeepClone().AsObject()], null, CancellationToken.None)).Single().Rejection;
        var freshJournal = new CommandJournal(Path.Combine(Path.GetTempPath(), $"rdc-sim-expired-{Guid.NewGuid():N}.json"), future);

        return new()
        {
            ["wrong_device"] = await Feed(b, env, TimeProvider.System),
            ["replay"] = await Feed(a, env, TimeProvider.System),
            ["tampered"] = await Feed(a, tampered, TimeProvider.System),
            ["unknown_type_forged"] = await Feed(a, unknown, TimeProvider.System),
            ["readdressed"] = await Feed(b, Readdress(env, b), TimeProvider.System),
            ["expired"] = await Feed(a, env, future, freshJournal), // genuine envelope, device clock past its expiry
        };
    }

    /// <summary>Re-addresses an envelope to another device without re-signing: still must be refused (signature first).</summary>
    private static JsonObject Readdress(JsonObject env, SimDevice d)
    {
        var e = env.DeepClone().AsObject();
        e["device_id"] = d.Id.ToString();
        e["cert_thumbprint"] = d.CertThumbprint;
        return e;
    }

    private sealed class ShiftedClock(TimeSpan by) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + by;
    }

    public async Task<bool> ReportAsync()
    {
        await _work;
        await Task.Delay(TimeSpan.FromSeconds(2)); // let the last results land
        var lat = _receiptSeconds.Order().ToArray();
        double P(double q) => lat.Length == 0 ? double.NaN : lat[Math.Min(lat.Length - 1, (int)(q * lat.Length))];
        Console.WriteLine($"Commands requested {_opt.Commands}, delivered {lat.Length}, undelivered {_requestedAt.Count}");
        Console.WriteLine($"Receipt latency s p50 {P(0.50):F2}  p95 {P(0.95):F2}  max {(lat.Length > 0 ? lat[^1] : double.NaN):F2}  (target p95 < 60)");
        foreach (var (code, n) in _errors) Console.WriteLine($"  error {code}: {n}");
        foreach (var (code, n) in _rejections) Console.WriteLine($"  {code}: {n}");

        var forged = _seen.IsEmpty ? [] : await ForgedScenariosAsync();
        foreach (var (name, r) in forged) Console.WriteLine($"  forged {name,-20} → {r}");
        var expected = new Dictionary<string, Rejection>
        {
            ["wrong_device"] = Rejection.WrongDeviceRejected, ["replay"] = Rejection.ReplayRejected, ["tampered"] = Rejection.SignatureMismatch,
            ["unknown_type_forged"] = Rejection.SignatureMismatch, ["readdressed"] = Rejection.SignatureMismatch, ["expired"] = Rejection.ExpiredRejected,
        };
        var forgedOk = forged.Count == expected.Count && expected.All(kv => forged[kv.Key] == kv.Value);

        var fleet = await _requester.GetFromJsonAsync<JsonElement>("v1/fleet/summary");
        Console.WriteLine($"Backend: commands 24h {fleet.GetProperty("commands24h")}, receipt p50 {fleet.GetProperty("receipt_p50_seconds")}s p95 {fleet.GetProperty("receipt_p95_seconds")}s");
        return lat.Length > 0 && P(0.95) < 60 && _requestedAt.IsEmpty && _rejections.IsEmpty && forgedOk;
    }
}
