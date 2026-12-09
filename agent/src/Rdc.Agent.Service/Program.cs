using System.Text.Json;
using Rdc.Agent.Core;
using Rdc.Agent.Service;

// RentFoxxy Device Control Agent — a disclosed Windows service (visible in Services and Programs and Features).
//   RdcAgent.exe                      run as the Windows service (LocalSystem, machine key store, settings from HKLM)
//   RdcAgent.exe --collect            print the allow-listed heartbeat + inventory this machine would send, then exit
//   RdcAgent.exe --dev-user-scope --endpoint https://localhost:5443/ [--enroll-token T] [--insecure-dev-tls]
//                                     dev only: run in the console as the current user (CurrentUser store, user key)
if (args.Contains("--collect"))
{
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        heartbeat = Collectors.Heartbeat(ServiceHealth.Healthy, null, TimeProvider.System),
        inventory = Collectors.Inventory(),
        key_protection_available = DeviceKey.TpmAvailable() ? "tpm" : "software_dpapi",
    }, new JsonSerializerOptions(Wire.Json) { WriteIndented = true }));
    return 0;
}

var settings = AgentSettings.From(args);
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = AgentConfig.ServiceName);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHostedService<AgentWorker>();
builder.Services.AddSingleton<SessionBridge>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SessionBridge>());
builder.Services.AddHostedService<CommandWorker>();
await builder.Build().RunAsync();
return 0;
