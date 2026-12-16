using System.Text.Json;
using Rdc.Agent.Core;
using Rdc.Agent.Service;

// Devisafe Everywhere Agent (code name RDC) — a disclosed Windows service (visible in Services and Programs and Features).
//   RdcAgent.exe                      run as the Windows service (LocalSystem, machine key store, settings from HKLM)
//   RdcAgent.exe --collect            print the allow-listed heartbeat + inventory this machine would send, then exit
//   RdcAgent.exe --dev-user-scope --endpoint https://localhost:5443/ [--enroll-token T] [--insecure-dev-tls]
//                                     dev only: run in the console as the current user (CurrentUser store, user key)
if (args.Contains("--collect"))
{
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        heartbeat = Collectors.Heartbeat(ServiceHealth.Healthy, null, TimeProvider.System),
        inventory = Collectors.Inventory(Guid.Empty),
        software_only_if_organisation_enabled = Collectors.Software(),
        key_protection_available = DeviceKey.TpmAvailable() ? "tpm" : "software_dpapi",
    }, new JsonSerializerOptions(Wire.Json) { WriteIndented = true }));
    return 0;
}

var settings = AgentSettings.From(args);
//   RdcAgent.exe --watchdog           scheduled task (SYSTEM, every 5 min): restart a stopped service, or only report it (co-managed)
//   RdcAgent.exe --report-uninstall   MSI custom action on removal: report agent_uninstalled, remove the watchdog task
if (args.Contains("--watchdog")) return await Tamper.RunWatchdogAsync(settings);
if (args.Contains("--report-uninstall")) return await Tamper.ReportUninstallAsync(settings);

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = AgentConfig.ServiceName);
if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
    builder.Services.AddSingleton<IHostLifetime, RdcServiceLifetime>(); // records SCM stops (not shutdowns) as tamper
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHostedService<AgentWorker>();
builder.Services.AddSingleton<SessionBridge>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SessionBridge>());
builder.Services.AddSingleton<LockHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LockHost>());
builder.Services.AddSingleton<LostModeHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LostModeHost>());
builder.Services.AddHostedService<CommandWorker>();
await builder.Build().RunAsync();
return 0;
