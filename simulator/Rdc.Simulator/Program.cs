using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Rdc.Agent.Core;

// Simulator: headless fake agents. Registers devices through the admin API, enrolls each with its own key + CSR,
// then sends heartbeats over real mTLS and reports latency. Uses the agent's own protocol code (Rdc.Agent.Core).
// With --commands N, every device also long-polls for commands and runs them through the agent's own CommandProcessor
// (validation, journal, signed receipt/result); a requester issues N refresh_inventory commands and receipt latency is reported.
// Then the forged-command scenarios run: wrong device, replay, tampered signature, expired — each must be refused with a
// security event.
//
//   rdc-sim --devices 50 --minutes 5 --interval-seconds 30 [--commands 100 --requester dev-itsupport]
//           [--admin http://localhost:5080/] [--agent https://localhost:5443/] [--oidc http://localhost:8081/default/]
//           [--operator dev-operator] [--insecure-dev-tls]
//
// Tokens come from the dev mock OIDC (client_credentials). Never point this at production.

if (args.Contains("--demo")) return await Demo.RunAsync(args); // realistic local demo data (Demo.cs)

var opt = Options.Parse(args);
using var admin = new HttpClient { BaseAddress = opt.Admin };
admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await DevTokenAsync(opt));

var runId = DateTimeOffset.UtcNow.ToString("yyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
Console.WriteLine($"Run {runId}: enrolling {opt.Devices} simulated devices…");
var sw = Stopwatch.StartNew();
var devices = new ConcurrentBag<SimDevice>();
await Parallel.ForEachAsync(Enumerable.Range(0, opt.Devices), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) =>
{
    try { devices.Add(await EnrollAsync(admin, opt, $"SIM{runId}{i:D5}", ct)); }
    catch (Exception e) { Console.Error.WriteLine($"enroll {i}: {e.Message}"); }
});
Console.WriteLine($"Enrolled {devices.Count}/{opt.Devices} in {sw.Elapsed.TotalSeconds:F1}s. Heartbeating for {opt.Minutes} min every {opt.IntervalSeconds}s (±30%)…");

var latencies = new ConcurrentBag<double>();
var errors = new ConcurrentDictionary<string, int>();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(opt.Minutes));
var commandRun = opt.Commands > 0 ? CommandRun.Start(opt, devices.ToList(), stop.Token) : null;
await Task.WhenAll(devices.Select(d => Task.Run(async () =>
{
    var api = new RdcClient(d.Http);
    // Spread the first heartbeat over one interval so the fleet does not stampede.
    try { await Task.Delay(TimeSpan.FromSeconds(Random.Shared.NextDouble() * opt.IntervalSeconds), stop.Token); } catch (OperationCanceledException) { return; }
    while (!stop.IsCancellationRequested)
    {
        var t = Stopwatch.GetTimestamp();
        try
        {
            await api.HeartbeatAsync(Heartbeat(), stop.Token);
            latencies.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }
        catch (OperationCanceledException) { break; }
        catch (RdcApiException e) { errors.AddOrUpdate(e.Code, 1, (_, n) => n + 1); }
        catch (HttpRequestException e) { errors.AddOrUpdate(e.HttpRequestError.ToString(), 1, (_, n) => n + 1); }
        var wait = TimeSpan.FromSeconds(opt.IntervalSeconds * (0.7 + 0.6 * Random.Shared.NextDouble()));
        try { await Task.Delay(wait, stop.Token); } catch (OperationCanceledException) { break; }
    }
})));

var sorted = latencies.Order().ToArray();
double P(double q) => sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))];
var total = sorted.Length + errors.Values.Sum();
Console.WriteLine($"Heartbeats ok: {sorted.Length}, errors: {errors.Values.Sum()} ({(total == 0 ? 0 : 100.0 * errors.Values.Sum() / total):F2}%)");
Console.WriteLine($"Latency ms p50 {P(0.50):F1}  p95 {P(0.95):F1}  p99 {P(0.99):F1}  max {(sorted.Length > 0 ? sorted[^1] : double.NaN):F1}");
foreach (var (code, n) in errors) Console.WriteLine($"  {code}: {n}");
var commandsOk = commandRun is null || await commandRun.ReportAsync();
foreach (var d in devices) d.Http.Dispose();
return errors.IsEmpty && sorted.Length > 0 && commandsOk ? 0 : 1;

static HeartbeatPayload Heartbeat() => new("sim-1.0.0", "Windows 11 Pro", "10.0.22631.4460", Environment.TickCount64 / 1000,
    PowerSource.Ac, 80, NetworkType.Wired, ServiceHealth.Healthy, null, DateTimeOffset.UtcNow);

static async Task<SimDevice> EnrollAsync(HttpClient admin, Options opt, string serial, CancellationToken ct)
{
    var reg = await PostAsync(admin, "v1/devices", new
    {
        rentfoxxy_asset_id = "RF-" + serial, serial_number = serial, manufacturer = "Simulated", model = "SimBook 1",
        business_critical = false, reason = "simulator run",
    }, ct);
    var id = reg.GetProperty("id").GetGuid();
    var token = (await PostAsync(admin, $"v1/devices/{id}/enrollment-tokens", null, ct)).GetProperty("token").GetString()!;

    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var csr = new CertificateRequest("CN=rdc-sim", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
    using var bootstrap = Agent(opt, null);
    var enrolled = await new RdcClient(bootstrap).EnrollAsync(
        new EnrollRequest(token, csr, serial, "Simulated", "SimBook 1", KeyProtection.SoftwareDpapi, "sim-1.0.0"), ct);
    using var pub = X509Certificate2.CreateFromPem(enrolled.CertificatePem);
    using var withKey = pub.CopyWithPrivateKey(key);
    // Windows TLS cannot use ephemeral CNG keys directly; round-trip through PKCS#12 (in memory only).
    var cert = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    var signer = ECDsa.Create(key.ExportParameters(includePrivateParameters: true));
    return new SimDevice(enrolled.DeviceId, Agent(opt, cert), signer, Convert.ToHexString(SHA256.HashData(pub.RawData)), enrolled.CommandSigningKeys);
}

static HttpClient Agent(Options opt, X509Certificate2? cert)
{
    var ssl = new SslClientAuthenticationOptions();
    if (cert is not null) ssl.ClientCertificates = [cert];
    if (opt.InsecureDevTls)
        ssl.RemoteCertificateValidationCallback = static (_, c, _, e) =>
            e == SslPolicyErrors.None || (e == SslPolicyErrors.RemoteCertificateChainErrors && c?.Subject == "CN=localhost");
    return new HttpClient(new SocketsHttpHandler { SslOptions = ssl }) { BaseAddress = opt.AgentEndpoint, Timeout = TimeSpan.FromSeconds(40) };
}

static async Task<JsonElement> PostAsync(HttpClient http, string path, object? body, CancellationToken ct)
{
    using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) };
    req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
    using var resp = await http.SendAsync(req, ct);
    var json = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
    return resp.IsSuccessStatusCode ? json : throw new InvalidOperationException($"{path}: {(int)resp.StatusCode} {json}");
}

static Task<string> DevTokenAsync(Options opt) => DevToken.GetAsync(opt, opt.Operator);

internal static class DevToken
{
    public static async Task<string> GetAsync(Options opt, string client)
    {
        using var http = new HttpClient();
        using var resp = await http.PostAsync(new Uri(opt.Oidc, "token"), new FormUrlEncodedContent(new Dictionary<string, string>
        {
        ["grant_type"] = "client_credentials", ["client_id"] = client, ["client_secret"] = "dev", ["scope"] = "openid",
    }));
    resp.EnsureSuccessStatusCode();
    return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
    }
}

internal sealed record SimDevice(Guid Id, HttpClient Http, ECDsa Key, string CertThumbprint, IReadOnlyList<SigningKey> SigningKeys);

internal sealed record Options(Uri Admin, Uri AgentEndpoint, Uri Oidc, string Operator, int Devices, double Minutes, int IntervalSeconds, bool InsecureDevTls,
    int Commands, string Requester)
{
    public static Options Parse(string[] a)
    {
        string Arg(string n, string d) => a.SkipWhile(x => x != n).Skip(1).FirstOrDefault() ?? d;
        var agent = AgentConfig.Parse(Arg("--agent", "https://localhost:5443/")).AgentEndpoint;
        var insecure = a.Contains("--insecure-dev-tls");
        if (insecure && !agent.IsLoopback) throw new ArgumentException("--insecure-dev-tls is only allowed for localhost.");
        return new Options(new Uri(Arg("--admin", "http://localhost:5080/")), agent, new Uri(Arg("--oidc", "http://localhost:8081/default/")),
            Arg("--operator", "dev-operator"), int.Parse(Arg("--devices", "10"), System.Globalization.CultureInfo.InvariantCulture),
            double.Parse(Arg("--minutes", "1"), System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(Arg("--interval-seconds", "30"), System.Globalization.CultureInfo.InvariantCulture), insecure,
            int.Parse(Arg("--commands", "0"), System.Globalization.CultureInfo.InvariantCulture), Arg("--requester", "dev-itsupport"));
    }
}
