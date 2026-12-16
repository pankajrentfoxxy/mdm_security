using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rdc.Agent.Core;

/// <summary>Lost mode as ordered by a signed, approved lost_mode_on (ADR-0025). Saved so that it survives a restart, banner included.</summary>
public sealed record LostModeState(Guid LostModeId, string Banner)
{
    /// <summary>Null when the payload is not one this agent can show honestly: without a banner text there is no Lost mode.</summary>
    public static LostModeState? From(JsonObject payload) =>
        payload["lost_mode_id"] is JsonValue i && i.TryGetValue<string>(out var s) && Guid.TryParse(s, out var id)
        && payload["banner"] is JsonValue b && b.TryGetValue<string>(out var text) && text.Length is > 0 and <= 600 ? new LostModeState(id, text) : null;

    public static LostModeState? Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<LostModeState>(File.ReadAllText(path), Wire.Json) : null;

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Wire.Json));
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed record Position(double Latitude, double Longitude, double AccuracyMetres);

/// <summary>Status is a location.v1 status. Position only with "ok".</summary>
public sealed record PositionReading(string Status, Position? Position = null);

public enum BannerState { Shown, NobodySignedIn, Failed }

/// <summary>
/// One location attempt. The order is the guarantee: the banner is confirmed on screen (or nobody is signed in to see one) before the
/// position is read. Nothing is stored on the device: a position that cannot be sent now is forgotten.
/// </summary>
public static class LostModeReporter
{
    public static async Task<(string Status, bool Ended)> RunAsync(LostModeState state, Func<CancellationToken, Task<BannerState>> showBanner,
        Func<CancellationToken, Task<PositionReading>> read, Func<JsonObject, CancellationToken, Task> send, TimeProvider clock, CancellationToken ct)
    {
        var r = await showBanner(ct) == BannerState.Failed ? new PositionReading("banner_not_shown") : await read(ct);
        try { await send(Body(state.LostModeId, r, clock.GetUtcNow()), ct); }
        catch (RdcApiException e) when (e.Code == "lost_mode_not_active") { return (r.Status, true); }
        return (r.Status, false);
    }

    internal static JsonObject Body(Guid lostModeId, PositionReading r, DateTimeOffset at)
    {
        var o = new JsonObject { ["schema_version"] = 1, ["lost_mode_id"] = lostModeId.ToString(), ["status"] = r.Status, ["captured_at"] = AgentMessages.Time(at) };
        if (r is { Status: "ok", Position: { } p })
        {
            o["latitude"] = p.Latitude;
            o["longitude"] = p.Longitude;
            o["accuracy_m"] = (int)Math.Clamp(Math.Ceiling(p.AccuracyMetres), 0, 10_000_000);
        }
        return o;
    }
}
