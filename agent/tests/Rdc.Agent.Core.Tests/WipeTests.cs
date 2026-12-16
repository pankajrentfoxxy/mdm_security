using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Rdc.Agent.Core;

namespace Rdc.Agent.Core.Tests;

/// <summary>ADR-0026. No test may ever call the real Windows reset: erase is always a counter here.</summary>
public sealed class WipeTests
{
    private int _erased;
    private readonly List<string> _shown = [];

    private static JsonObject Order(string serial = "ABC123") => new() { ["wipe_id"] = Guid.NewGuid().ToString(), ["serial_number"] = serial };

    private static JsonObject WithNotice(int seconds)
    {
        var o = Order();
        o["notice"] = "Vendor is erasing this laptop."; o["support_contact"] = "help@vendor.test"; o["vendor_name"] = "Vendor"; o["warning_seconds"] = seconds;
        return o;
    }

    private Task<ExecutionResult> Run(JsonObject o, bool installed = true, string own = "ABC123", bool noticeFails = false, TimeProvider? clock = null, CancellationToken ct = default) =>
        WipeRunner.RunAsync(o, installed, own, (text, _, _, _) => { _shown.Add(text); return noticeFails ? throw new IOException() : Task.CompletedTask; },
            () => { _erased++; return ExecutionResult.Ok; }, clock ?? TimeProvider.System, ct);

    [Fact]
    public async Task Nothing_is_erased_unless_the_order_names_this_laptop_and_the_service_is_installed()
    {
        Assert.Equal("wrong_device", (await Run(Order("OTHER"))).ResultCode);
        Assert.Equal("wrong_device", (await Run(Order(), own: "")).ResultCode);
        Assert.Equal("wipe_not_supported", (await Run(Order(), installed: false)).ResultCode);
        Assert.Equal("invalid_payload", (await Run([])).ResultCode);
        Assert.Equal("invalid_payload", (await Run(WithNotice(-1))).ResultCode);
        Assert.Equal("invalid_payload", (await Run(WithNotice(86400))).ResultCode);
        Assert.Equal(0, _erased);
        Assert.Equal("ok", (await Run(Order(" abc123 "))).ResultCode);
        Assert.Equal(1, _erased);
        Assert.Empty(_shown);
    }

    [Fact]
    public async Task The_final_notice_is_shown_and_gets_its_time_before_anything_is_erased()
    {
        var clock = new FakeTimeProvider();
        var run = Run(WithNotice(300), clock: clock);
        Assert.Single(_shown);
        clock.Advance(TimeSpan.FromSeconds(299));
        Assert.Equal((false, 0), (run.IsCompleted, _erased));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("ok", (await run).ResultCode);
        Assert.Equal(1, _erased);

        Assert.Equal("ok", (await Run(WithNotice(0), noticeFails: true)).ResultCode); // nobody signed in
        Assert.Equal(2, _erased);
        using var stop = new CancellationTokenSource();
        var stopped = Run(WithNotice(300), clock: clock, ct: stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);
        Assert.Equal(2, _erased);
    }
}
