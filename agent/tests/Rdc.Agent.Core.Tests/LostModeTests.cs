using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Rdc.Agent.Core;

namespace Rdc.Agent.Core.Tests;

/// <summary>ADR-0025, device logic. The Windows parts (location service, banner on a real desktop) are in docs/runbooks/lost-mode-test.md.</summary>
public sealed class LostModeTests
{
    private static readonly LostModeState State = new(Guid.CreateVersion7(), "Location is being shared with Acme because this laptop was reported lost.");
    private static readonly JsonSchema Location = Load("location.v1.schema.json");
    private static readonly JsonSchema Software = Load("software.v1.schema.json");

    private static JsonSchema Load(string n) =>
        JsonSchema.FromText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", n)), new BuildOptions { SchemaRegistry = new SchemaRegistry() });

    private static bool Valid(JsonSchema s, string json) => s.Evaluate(JsonDocument.Parse(json).RootElement).IsValid;

    private static async Task<(string Status, bool Ended, List<string> Steps, JsonObject? Sent)> RunAsync(BannerState banner, PositionReading reading, Exception? refuse = null)
    {
        var steps = new List<string>();
        JsonObject? sent = null;
        var (status, ended) = await LostModeReporter.RunAsync(State,
            _ => { steps.Add("banner"); return Task.FromResult(banner); },
            _ => { steps.Add("read"); return Task.FromResult(reading); },
            (o, _) => { steps.Add("send"); sent = o; return refuse is null ? Task.CompletedTask : Task.FromException(refuse); },
            TimeProvider.System, CancellationToken.None);
        return (status, ended, steps, sent);
    }

    private static readonly PositionReading Fix = new("ok", new Position(12.971599, 77.594566, 34.2));

    [Fact]
    public async Task The_position_is_read_only_after_the_banner_is_confirmed()
    {
        var r = await RunAsync(BannerState.Shown, Fix);
        Assert.Equal(["banner", "read", "send"], r.Steps);
        Assert.Equal(35, r.Sent!["accuracy_m"]!.GetValue<int>());
        Assert.True(Valid(Location, r.Sent.ToJsonString()));

        r = await RunAsync(BannerState.Failed, Fix);
        Assert.Equal(["banner", "send"], r.Steps); // the position was never read
        Assert.Equal("banner_not_shown", r.Status);
        Assert.False(r.Sent!.ContainsKey("latitude"));
        Assert.True(Valid(Location, r.Sent.ToJsonString()));

        Assert.Equal(["banner", "read", "send"], (await RunAsync(BannerState.NobodySignedIn, Fix)).Steps);
    }

    [Fact]
    public async Task Failures_are_reported_without_a_position_and_the_backend_can_end_it()
    {
        var off = await RunAsync(BannerState.Shown, new PositionReading("windows_location_off"));
        Assert.True(Valid(Location, off.Sent!.ToJsonString()));
        Assert.False(off.Ended);
        Assert.True((await RunAsync(BannerState.Shown, Fix, new RdcApiException(409, "lost_mode_not_active", null))).Ended);
        await Assert.ThrowsAsync<HttpRequestException>(() => RunAsync(BannerState.Shown, Fix, new HttpRequestException())); // offline: Lost mode stays on, nothing is queued
    }

    [Fact]
    public void Lost_mode_needs_a_banner_text_and_survives_a_restart()
    {
        Assert.Null(LostModeState.From(new JsonObject { ["lost_mode_id"] = Guid.NewGuid().ToString() }));
        Assert.Null(LostModeState.From(new JsonObject { ["lost_mode_id"] = Guid.NewGuid().ToString(), ["banner"] = "" }));
        Assert.Null(LostModeState.From(new JsonObject { ["lost_mode_id"] = "x", ["banner"] = "text" }));
        var path = Path.Combine(Path.GetTempPath(), $"rdc-lost-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Null(LostModeState.Load(path));
            State.Save(path);
            Assert.Equal(State, LostModeState.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Software_payload_matches_the_allow_list() =>
        Assert.True(Valid(Software, JsonSerializer.Serialize(new SoftwarePayload([new("7-Zip", "24.09", "Igor Pavlov"), new("Tool", null, null)]), Wire.Json)));
}
