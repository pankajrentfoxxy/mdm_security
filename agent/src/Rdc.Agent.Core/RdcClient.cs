using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rdc.Agent.Core;

/// <summary>Outbound HTTPS calls to the RDC agent endpoint. The agent never listens on a port.</summary>
public sealed class RdcClient(HttpClient http)
{
    public Task<EnrollResponse> EnrollAsync(EnrollRequest req, CancellationToken ct) => PostAsync<EnrollResponse>("v1/devices/enroll", req, ct);

    public Task<EnrollResponse> RenewAsync(RenewRequest req, CancellationToken ct) => PostAsync<EnrollResponse>("v1/agents/cert/renew", req, ct);

    public Task<HeartbeatResponse> HeartbeatAsync(HeartbeatPayload hb, CancellationToken ct) => PostAsync<HeartbeatResponse>("v1/agents/heartbeat", hb, ct);

    public Task<JsonElement> BacklogAsync(IReadOnlyList<HeartbeatPayload> hbs, CancellationToken ct) => PostAsync<JsonElement>("v1/agents/heartbeat/backlog", hbs, ct);

    public Task<JsonElement> InventoryAsync(InventoryPayload inv, CancellationToken ct) => PostAsync<JsonElement>("v1/agents/inventory", inv, ct);

    public Task SoftwareAsync(SoftwarePayload software, CancellationToken ct) => PostAsync<JsonElement>("v1/agents/software", software, ct);

    public Task LocationAsync(JsonObject report, CancellationToken ct) => PostAsync<JsonElement>("v1/agents/location", report, ct);

    /// <summary>Long-poll (ADR-0002). The server holds the request up to <paramref name="waitSeconds"/>; keep it below the HttpClient timeout.</summary>
    public async Task<IReadOnlyList<JsonObject>> PollCommandsAsync(int waitSeconds, CancellationToken ct)
    {
        using var resp = await http.GetAsync($"v1/agents/commands?wait={waitSeconds}", ct);
        return (await ReadAsync<AgentCommandsResponse>(resp, ct)).Commands;
    }

    public Task<JsonElement> CommandReceiptAsync(Guid commandId, JsonObject receipt, CancellationToken ct) =>
        PostAsync<JsonElement>($"v1/agents/commands/{commandId}/receipt", receipt, ct);

    public Task<JsonElement> CommandResultAsync(Guid commandId, JsonObject result, CancellationToken ct) =>
        PostAsync<JsonElement>($"v1/agents/commands/{commandId}/result", result, ct);

    public Task<JsonElement> NoticeDismissedAsync(Guid commandId, JsonObject message, CancellationToken ct) =>
        PostAsync<JsonElement>($"v1/agents/commands/{commandId}/notice-dismissed", message, ct);

    public Task<JsonElement> SecurityEventAsync(JsonObject ev, CancellationToken ct) => PostAsync<JsonElement>("v1/security-events", ev, ct);

    /// <summary>Null when nothing is offered (204).</summary>
    public async Task<UpdateOffer?> UpdateOfferAsync(string currentVersion, CancellationToken ct)
    {
        using var resp = await http.GetAsync($"v1/agents/update?current_version={Uri.EscapeDataString(currentVersion)}", ct);
        return resp.StatusCode == System.Net.HttpStatusCode.NoContent ? null : await ReadAsync<UpdateOffer>(resp, ct);
    }

    public async Task<byte[]> DownloadAsync(string path, CancellationToken ct)
    {
        using var resp = await http.GetAsync(path, ct);
        if (!resp.IsSuccessStatusCode) await ReadAsync<JsonElement>(resp, ct); // throws RdcApiException
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task EscrowBitLockerAsync(BitLockerEscrowRequest req, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync("v1/agents/escrow/bitlocker", req, Wire.Json, ct);
        if (!resp.IsSuccessStatusCode) await ReadAsync<JsonElement>(resp, ct);
    }

    public async Task UpdateReportAsync(UpdateReport report, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync("v1/agents/update/report", report, Wire.Json, ct);
        if (!resp.IsSuccessStatusCode) await ReadAsync<JsonElement>(resp, ct);
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync(path, body, Wire.Json, ct);
        return await ReadAsync<T>(resp, ct);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage resp, CancellationToken ct)
    {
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
