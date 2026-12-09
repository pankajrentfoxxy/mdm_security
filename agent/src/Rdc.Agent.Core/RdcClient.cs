using System.Net.Http.Json;
using System.Text.Json;

namespace Rdc.Agent.Core;

/// <summary>Outbound HTTPS calls to the RDC agent endpoint. The agent never listens on a port.</summary>
public sealed class RdcClient(HttpClient http)
{
    public Task<EnrollResponse> EnrollAsync(EnrollRequest req, CancellationToken ct) => PostAsync<EnrollResponse>("v1/devices/enroll", req, ct);

    public Task<EnrollResponse> RenewAsync(RenewRequest req, CancellationToken ct) => PostAsync<EnrollResponse>("v1/agents/cert/renew", req, ct);

    public Task<HeartbeatResponse> HeartbeatAsync(HeartbeatPayload hb, CancellationToken ct) => PostAsync<HeartbeatResponse>("v1/agents/heartbeat", hb, ct);

    public Task<JsonElement> BacklogAsync(IReadOnlyList<HeartbeatPayload> hbs, CancellationToken ct) => PostAsync<JsonElement>("v1/agents/heartbeat/backlog", hbs, ct);

    public Task<JsonElement> InventoryAsync(InventoryPayload inv, CancellationToken ct) => PostAsync<JsonElement>("v1/agents/inventory", inv, ct);

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync(path, body, Wire.Json, ct);
        if (resp.IsSuccessStatusCode) return (await resp.Content.ReadFromJsonAsync<T>(Wire.Json, ct))!;
        string code = "http_error", detail = "";
        try
        {
            var p = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (p.TryGetProperty("code", out var c)) code = c.GetString() ?? code;
            if (p.TryGetProperty("detail", out var d)) detail = d.GetString() ?? "";
        }
        catch (JsonException) { }
        throw new RdcApiException((int)resp.StatusCode, code, detail);
    }
}
