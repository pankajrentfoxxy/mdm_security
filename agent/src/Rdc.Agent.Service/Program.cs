using Rdc.Agent.Core;

// Phase 0 skeleton: a disclosed, visible Windows Service host. Enrollment, heartbeat and inventory arrive in Phase 1.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = AgentConfig.ServiceName);
builder.Services.AddHostedService<AgentWorker>();
await builder.Build().RunAsync();

internal sealed partial class AgentWorker(ILogger<AgentWorker> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(log, AgentConfig.DisplayName);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Name} started (not enrolled; enrollment arrives in Phase 1)")]
    private static partial void LogStarted(ILogger logger, string name);
}
