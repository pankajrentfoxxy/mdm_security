using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rdc.Agent.Core;

/// <summary>
/// Demo data for the local console (Phase U): realistic laptops and fictional customers, live heartbeats until Ctrl+C,
/// and a few genuine problems (BitLocker off, Defender off, a swapped memory module, a worn battery) so alerts appear.
/// Everything goes through the real APIs: admin API, signed CRM events and mTLS agent calls. Never point this at production.
///
///   RDC_DEMO_ERP_SECRET=&lt;same value as the API's Erp__InboundSecrets__0&gt; rdc-sim --demo [--insecure-dev-tls]
/// </summary>
internal static class Demo
{
    private sealed record Model(string Make, string Name, string Cpu, long Ram, string Disk, long DiskBytes, string BiosVendor, string Bios, Func<int, string> Serial);

    private static readonly Model[] Models =
    [
        new("Dell Inc.", "Latitude 5440", "13th Gen Intel(R) Core(TM) i5-1345U", 16L << 30, "KIOXIA KBG50ZNV512G", 512_110_190_592, "Dell Inc.", "1.18.0", i => $"{(char)('B' + i % 20)}{i * 7919 % 9000 + 1000}{(char)('K' + i % 10)}{i % 9}"),
        new("Dell Inc.", "Latitude 7440", "13th Gen Intel(R) Core(TM) i7-1365U", 32L << 30, "SK hynix PC801 1TB", 1_024_209_543_168, "Dell Inc.", "1.16.1", i => $"{(char)('C' + i % 20)}{i * 4877 % 9000 + 1000}{(char)('L' + i % 10)}{(i + 3) % 9}"),
        new("HP", "EliteBook 840 G10", "13th Gen Intel(R) Core(TM) i5-1335U", 16L << 30, "Samsung PM9B1 512GB", 512_110_190_592, "HP", "V70 Ver. 01.05.02", i => $"5CG3{i * 3571 % 900000 + 100000}"),
        new("HP", "ProBook 450 G10", "13th Gen Intel(R) Core(TM) i5-1335U", 8L << 30, "Micron 2400 256GB", 256_060_514_304, "HP", "V83 Ver. 01.02.04", i => $"5CD3{i * 2087 % 900000 + 100000}"),
        new("LENOVO", "ThinkPad T14 Gen 4", "AMD Ryzen 7 PRO 7840U", 32L << 30, "SAMSUNG MZVL2512HCJQ", 512_110_190_592, "LENOVO", "R2FET41W (1.21)", i => $"PF4{(char)('A' + i % 26)}{i * 6151 % 9000 + 1000}"),
        new("LENOVO", "ThinkPad E14 Gen 5", "13th Gen Intel(R) Core(TM) i5-1335U", 16L << 30, "WDC PC SN740 512GB", 512_110_190_592, "LENOVO", "R2AET45W (1.19)", i => $"PW0{(char)('B' + i % 24)}{i * 5281 % 9000 + 1000}"),
    ];

    private static readonly (string Id, string Name, string Support)[] Customers =
    [
        ("C-1001", "Acme Technologies Pvt Ltd", "it@acme-tech.example"),
        ("C-1002", "Bluepeak Consulting LLP", "+91 80 4000 1002"),
        ("C-1003", "Kaveri Analytics Pvt Ltd", "helpdesk@kaveri.example"),
        ("C-1004", "Northwind Retail India", "+91 22 6100 1004"),
        ("C-1005", "Sahyadri Design Studio", "office@sahyadri.example"),
        ("C-1006", "Tarang Fintech Pvt Ltd", "itops@tarang.example"),
    ];

    private sealed record Demodevice(SimDevice Sim, string Asset, Model Model, string Serial, bool Silent)
    {
        /// <summary>Set by a wipe order: the pretend laptop stops talking, as an erased one would.</summary>
        public bool Erased { get; set; }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var opt = Options.Parse(args);
        var run = DateTimeOffset.UtcNow.ToString("HHmm", CultureInfo.InvariantCulture);
        using var admin = await ClientAsync(opt, "dev-platform-admin");
        await GrantDemoRolesAsync(opt, admin);
        using var ops = await ClientAsync(opt, "dev-operator");

        var secret = Environment.GetEnvironmentVariable("RDC_DEMO_ERP_SECRET");
        if (secret is null) Console.WriteLine("RDC_DEMO_ERP_SECRET not set: skipping customers and contracts (devices stay in stock).");
        else await CustomersAsync(opt, secret);

        // 36 laptops: 26 with customers, 8 in stock, 2 registered but never set up.
        Console.WriteLine("Registering and enrolling 36 laptops…");
        var devices = new List<Demodevice>();
        for (var i = 0; i < 36; i++)
        {
            var m = Models[i % Models.Length];
            var serial = m.Serial(i + int.Parse(run, CultureInfo.InvariantCulture));
            var asset = $"RF-LT-{1001 + i + int.Parse(run, CultureInfo.InvariantCulture) % 50 * 40}";
            var id = (await PostAsync(ops, "v1/devices", new
            {
                rentfoxxy_asset_id = asset, serial_number = serial, manufacturer = m.Make, model = m.Name, business_critical = i % 11 == 3, reason = "demo data",
            })).GetProperty("id").GetGuid();
            if (i >= 34) continue; // never set up
            var sim = await EnrollAsync(opt, ops, id, serial, m);
            devices.Add(new Demodevice(sim, asset, m, serial, Silent: i is 7 or 19 or 30));
            if (secret is not null && i < 26)
                await ErpAsync(opt, secret, "device.dispatched", new JsonObject
                {
                    ["asset_id"] = asset, ["erp_contract_id"] = $"K-24{100 + i % Customers.Length}",
                    ["dispatched_at"] = DateTimeOffset.UtcNow.AddDays(-(i * 9 % 200 + 5)).ToString("O"),
                });
        }

        Console.WriteLine("Sending hardware reports…");
        foreach (var (d, i) in devices.Select((d, i) => (d, i)))
            await new RdcClient(d.Sim.Http).InventoryAsync(Inventory(d, i, problem: false), CancellationToken.None);
        // A second report: a few devices now have a genuine problem, which raises the matching alert.
        foreach (var (d, i) in devices.Select((d, i) => (d, i)).Where(x => x.i is 2 or 9 or 14 or 21 or 27))
            await new RdcClient(d.Sim.Http).InventoryAsync(Inventory(d, i, problem: true), CancellationToken.None);

        await CommandsAsync(opt, devices);

        Console.WriteLine($"Demo ready: {devices.Count} laptops reporting every ~10 minutes ({devices.Count(d => d.Silent)} go silent). Press Ctrl+C to stop.");
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        await Task.WhenAll(devices.Select(d => Task.Run(() => HeartbeatLoopAsync(d, stop.Token))).Concat(devices.Select(d => Task.Run(() => PollLoopAsync(d, stop.Token)))));
        return 0;
    }

    private static InventoryPayload Inventory(Demodevice d, int i, bool problem)
    {
        var m = d.Model;
        var ramSerial = $"{d.Serial}-M";
        var memory = new List<MemoryComponent> { new(ramSerial + "1", "DIMM A", m.Ram / 2, "Samsung", "M425R1GB4BB0-CQKOD"), new(ramSerial + "2", "DIMM B", m.Ram / 2, "Samsung", "M425R1GB4BB0-CQKOD") };
        if (problem && i == 14) memory[1] = new("ZZ" + ramSerial, "DIMM B", m.Ram / 2, "Crucial", "CT8G48C40S5.M4A1"); // swapped module
        var design = 54_000;
        var full = problem && i == 27 ? 22_000 : 48_000 - i * 180; // worn battery
        var bitlockerOff = problem && (i == 2 || i == 21);
        return new InventoryPayload(m.Make, m.Name, d.Serial, m.BiosVendor, m.Bios, "Windows 11 Pro", i % 5 == 0 ? "10.0.22631.4602" : "10.0.26100.2605",
            new TpmInfo(true, "2.0"), SecureBootState.Enabled, m.Cpu, m.Ram, [new DiskInfo(m.Disk, m.DiskBytes)],
            [new BitLockerVolume("C:", bitlockerOff ? "off" : "on")], DomainJoined: false, EntraJoined: i % 3 == 0, MdmEnrolled: false, UserLoggedOn: true,
            new Components([new DiskComponent($"{d.Serial}-D1", m.Disk, m.DiskBytes, DiskBus.Nvme, ComponentHealth.Healthy)], memory,
                [new BatteryComponent($"{d.Serial}-B", design, full, 80 + i * 13)], new Baseboard(m.Make, m.Name, d.Serial + "BB"), [Components.NicId(d.Sim.Id, $"00:1A:2B:{i:X2}:4C:5D")]),
            new Posture(problem && i == 9 ? Toggle.Off : Toggle.On, Toggle.On, DateTimeOffset.UtcNow.AddDays(-(i % 12) - 1), LocalAdminSignedIn: i % 4 == 1,
                DateTimeOffset.UtcNow.AddHours(-(i % 30) - 2), SafeMode: false));
    }

    private static readonly SoftwareItem[] Software =
        [new("7-Zip", "24.09", "Igor Pavlov"), new("Google Chrome", "131.0.6778.140", "Google LLC"), new("Microsoft 365 Apps", "16.0.18227.20162", "Microsoft Corporation"), new("Zoom Workplace", "6.2.11", "Zoom Communications, Inc.")];

    private static async Task HeartbeatLoopAsync(Demodevice d, CancellationToken stop)
    {
        var api = new RdcClient(d.Sim.Http);
        var started = Environment.TickCount64;
        var battery = 100 - d.Asset.GetHashCode() % 40;
        try { await Task.Delay(TimeSpan.FromSeconds(Random.Shared.NextDouble() * 20), stop); } catch (OperationCanceledException) { return; }
        for (var n = 0; !stop.IsCancellationRequested; n++)
        {
            if (d.Erased || (d.Silent && n >= 1)) return; // these stop after the first report: "missed reports" after 30 minutes
            var onBattery = n % 20 > 12;
            battery = Math.Clamp(battery + (onBattery ? -1 : 1), 15, 100);
            try
            {
                var hb = await api.HeartbeatAsync(new HeartbeatPayload("1.3.0", "Windows 11 Pro", "10.0.26100.2605", (Environment.TickCount64 - started) / 1000 + 3600 * 5,
                    onBattery ? PowerSource.Battery : PowerSource.Ac, battery, n % 3 == 0 ? NetworkType.Wired : NetworkType.Wifi, ServiceHealth.Healthy, null,
                    DateTimeOffset.UtcNow), stop);
                if (hb.SoftwareInventory) await api.SoftwareAsync(new SoftwarePayload(Software), stop);
            }
            catch (Exception e) when (e is RdcApiException or HttpRequestException) { }
            catch (OperationCanceledException) { return; }
            try { await Task.Delay(TimeSpan.FromSeconds(540 + Random.Shared.Next(120)), stop); } catch (OperationCanceledException) { return; } // the real 10-minute interval, with jitter
        }
    }

    /// <summary>Picks up commands and runs them through the agent's own validator and processor (signed receipts and results).</summary>
    private static async Task PollLoopAsync(Demodevice d, CancellationToken stop)
    {
        if (d.Silent) return;
        LostModeState? lost = null;
        var nextPosition = DateTimeOffset.MaxValue;
        var journal = new CommandJournal(Path.Combine(Directory.CreateTempSubdirectory("rdc-demo").FullName, "journal.json"), TimeProvider.System);
        var api = new RdcClient(d.Sim.Http);
        var processor = new CommandProcessor(api, new CommandValidator(d.Sim.SigningKeys, d.Sim.Id, d.Sim.CertThumbprint, journal, TimeProvider.System), journal, d.Sim.Id,
            data => d.Sim.Key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
            (c, _) =>
            {
                if (c.Type == "lost_mode_on") lost = LostModeState.From(c.Payload);
                if (c.Type == "lost_mode_off") lost = null;
                if (WipeRunner.IsType(c.Type)) d.Erased = true;
                if (c.Type is "lost_mode_on" or "locate_now") nextPosition = DateTimeOffset.UtcNow.AddSeconds(3); // after the result has been accepted
                return Task.FromResult(c.Type == "show_notice" ? ExecutionResult.Ok with { ShownAt = DateTimeOffset.UtcNow } : ExecutionResult.Ok);
            }, TimeProvider.System);
        while (!stop.IsCancellationRequested && !d.Erased)
        {
            try
            {
                await processor.ProcessAsync(await api.PollCommandsAsync(lost is null ? 25 : 5, stop), null, stop);
                if (lost is { } l && DateTimeOffset.UtcNow >= nextPosition)
                {
                    nextPosition = DateTimeOffset.UtcNow.AddMinutes(15);
                    var at = new Position(12.9716 + (Random.Shared.NextDouble() - 0.5) / 100, 77.5946 + (Random.Shared.NextDouble() - 0.5) / 100, 45); // made up: central Bengaluru
                    if ((await LostModeReporter.RunAsync(l, _ => Task.FromResult(BannerState.Shown), _ => Task.FromResult(new PositionReading("ok", at)), api.LocationAsync, TimeProvider.System, stop)).Ended) lost = null;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is RdcApiException or HttpRequestException) { try { await Task.Delay(2000, stop); } catch (OperationCanceledException) { return; } }
        }
    }

    private static async Task CommandsAsync(Options opt, List<Demodevice> devices)
    {
        using var tech = await ClientAsync(opt, "dev-itsupport");
        foreach (var d in devices.Where(d => !d.Silent).Take(6))
            try { await PostAsync(tech, $"v1/devices/{d.Sim.Id}/commands", new { type = "refresh_inventory", reason = "Routine hardware check (demo)", payload = (object?)null, expires_in_seconds = (int?)null, business_critical_acknowledged = false }); }
            catch (InvalidOperationException e) { Console.WriteLine("  command: " + e.Message); }
    }

    private static async Task CustomersAsync(Options opt, string secret)
    {
        Console.WriteLine("Creating customers and contracts through signed CRM events…");
        for (var i = 0; i < Customers.Length; i++)
        {
            var (id, name, support) = Customers[i];
            await ErpAsync(opt, secret, "customer.upserted", new JsonObject { ["erp_customer_id"] = id, ["name"] = name, ["support_contact"] = support });
            await ErpAsync(opt, secret, "contract.upserted", new JsonObject
            {
                ["erp_contract_id"] = $"K-24{100 + i}", ["erp_customer_id"] = id, ["status"] = "active",
                ["start_date"] = DateTime.UtcNow.AddMonths(-8 + i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["end_date"] = DateTime.UtcNow.AddMonths(10 + i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            });
        }
        await ErpAsync(opt, secret, "contract.overdue_case_opened", new JsonObject { ["erp_contract_id"] = "K-24103", ["case_ref"] = "CASE-58213" });
    }

    private static async Task ErpAsync(Options opt, string secret, string type, JsonObject data)
    {
        var body = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["message_id"] = Guid.NewGuid().ToString(), ["type"] = type, ["occurred_at"] = DateTimeOffset.UtcNow.ToString("O"), ["source"] = "crm", ["data"] = data,
        }.ToJsonString());
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sig = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), (byte[])[.. Encoding.UTF8.GetBytes($"{ts}.POST /v1/erp/events."), .. body]));
        using var http = new HttpClient { BaseAddress = opt.Admin };
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/erp/events") { Content = new ByteArrayContent(body) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.Add("RDC-Timestamp", ts.ToString(CultureInfo.InvariantCulture));
        req.Headers.Add("RDC-Signature", "v1=" + sig);
        using var resp = await http.SendAsync(req);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"CRM event {type}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }

    /// <summary>Gives the dev test users everyday roles so the console shows real pages (audited role grants, as a person would do).</summary>
    private static async Task GrantDemoRolesAsync(Options opt, HttpClient admin)
    {
        (string Sub, string[] Roles)[] wanted = [("dev-operator", ["operations", "security_admin", "finance"]), ("dev-itsupport", ["technician", "security_approver"]), ("dev-approver", ["security_approver"])];
        foreach (var (sub, _) in wanted) { using var c = await ClientAsync(opt, sub); await c.GetAsync("v1/me"); } // first sign-in creates the user
        var users = (await admin.GetFromJsonAsync<JsonElement>("v1/users")).GetProperty("items").EnumerateArray().ToList();
        foreach (var (sub, roles) in wanted)
        {
            var u = users.FirstOrDefault(x => x.TryGetProperty("idp_subject", out var s) && s.GetString() == sub || x.GetProperty("display_name").GetString() == sub);
            if (u.ValueKind == JsonValueKind.Undefined) { Console.WriteLine($"  user {sub} not found; grant roles in the console"); continue; }
            var have = u.GetProperty("roles").EnumerateArray().Where(r => r.GetProperty("revoked_at").ValueKind == JsonValueKind.Null).Select(r => r.GetProperty("role").GetString()).ToHashSet();
            foreach (var r in roles.Where(r => !have.Contains(r)))
                await PostAsync(admin, $"v1/users/{u.GetProperty("id").GetString()}/role-assignments", new { role = r, reason = "Local demo: product owner trying the console", expires_at = (string?)null });
        }
    }

    private static async Task<SimDevice> EnrollAsync(Options opt, HttpClient ops, Guid id, string serial, Model m)
    {
        var token = (await PostAsync(ops, $"v1/devices/{id}/enrollment-tokens", null)).GetProperty("token").GetString()!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=rdc-demo", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        using var bootstrap = AgentHttp(opt, null);
        var enrolled = await new RdcClient(bootstrap).EnrollAsync(new EnrollRequest(token, csr, serial, m.Make, m.Name, KeyProtection.Tpm, "1.3.0"), CancellationToken.None);
        using var pub = X509Certificate2.CreateFromPem(enrolled.CertificatePem);
        using var withKey = pub.CopyWithPrivateKey(key);
        var cert = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
        var signer = ECDsa.Create(key.ExportParameters(includePrivateParameters: true));
        return new SimDevice(enrolled.DeviceId, AgentHttp(opt, cert), signer, Convert.ToHexString(SHA256.HashData(pub.RawData)), enrolled.CommandSigningKeys);
    }

    private static HttpClient AgentHttp(Options opt, X509Certificate2? cert)
    {
        var ssl = new SslClientAuthenticationOptions();
        if (cert is not null) ssl.ClientCertificates = [cert];
        if (opt.InsecureDevTls)
            ssl.RemoteCertificateValidationCallback = static (_, c, _, e) =>
                e == SslPolicyErrors.None || (e == SslPolicyErrors.RemoteCertificateChainErrors && c?.Subject == "CN=localhost");
        return new HttpClient(new SocketsHttpHandler { SslOptions = ssl }) { BaseAddress = opt.AgentEndpoint, Timeout = TimeSpan.FromSeconds(40) };
    }

    private static async Task<HttpClient> ClientAsync(Options opt, string sub)
    {
        var c = new HttpClient { BaseAddress = opt.Admin };
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await DevToken.GetAsync(opt, sub));
        return c;
    }

    private static async Task<JsonElement> PostAsync(HttpClient http, string path, object? body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"{path}: {(int)resp.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }
}
