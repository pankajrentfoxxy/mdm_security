using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Json.Schema;
using Microsoft.AspNetCore.Http;
using Rdc.Platform.Crypto;

namespace Rdc.Platform.Http;

/// <summary>
/// Validates agent input against the shared schemas in /shared (telemetry allow-list and signed agent messages).
/// Unknown fields are rejected, never stored; errors name locations and keywords, never the submitted values.
/// </summary>
public static class SchemaGate
{
    public static readonly JsonSchema Heartbeat = Load("heartbeat.v1.schema.json");
    public static readonly JsonSchema Inventory = Load("inventory.v1.schema.json");
    public static readonly JsonSchema InventoryV2 = Load("inventory.v2.schema.json");
    public static readonly JsonSchema Location = Load("location.v1.schema.json");
    public static readonly JsonSchema Software = Load("software.v1.schema.json");
    public static readonly JsonSchema CommandReceipt = Load("command-receipt.v1.schema.json");
    public static readonly JsonSchema CommandResult = Load("command-result.v1.schema.json");
    public static readonly JsonSchema SecurityEvent = Load("security-event.v1.schema.json");
    public static readonly JsonSchema NoticeDismissed = Load("notice-dismissed.v1.schema.json");
    public static readonly JsonSchema ErpEvent = Load("erp-event.v1.schema.json");

    private static readonly EvaluationOptions Options = new() { OutputFormat = OutputFormat.List, RequireFormatValidation = true };
    private const int MaxBodyBytes = 32 * 1024;

    private static JsonSchema Load(string name)
    {
        using var s = typeof(SchemaGate).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"missing {name}");
        using var r = new StreamReader(s);
        return JsonSchema.FromText(r.ReadToEnd());
    }

    /// <returns>null when valid, else 400 unknown_field / 400 invalid_telemetry.</returns>
    public static IResult? Check(JsonSchema schema, JsonElement body)
    {
        var result = schema.Evaluate(body, Options);
        if (result.IsValid) return null;
        var errors = (result.Details ?? []).Where(d => d.Errors is { Count: > 0 }).ToList();
        var where = string.Join("; ", errors.Take(10).Select(d => $"{d.InstanceLocation} ({string.Join(",", d.Errors!.Keys)})"));
        return errors.Any(d => d.Errors!.ContainsKey("additionalProperties"))
            ? Problems.Of(400, "unknown_field", "Payload contains fields outside the allowed schema: " + where)
            : Problems.Of(400, "invalid_telemetry", where);
    }

    /// <summary>Reads a JSON body (≤ 32 KiB × <paramref name="sizeFactor"/>), object only unless arrays are allowed.</summary>
    public static async Task<(JsonElement Body, IResult? Error)> ReadAsync(HttpRequest request, CancellationToken ct, bool allowArray = false, int sizeFactor = 1)
    {
        if (request.ContentLength > MaxBodyBytes * sizeFactor) return (default, Problems.Of(413, "payload_too_large"));
        try
        {
            using var doc = await JsonDocument.ParseAsync(request.Body, default, ct);
            return doc.RootElement.ValueKind == JsonValueKind.Object || (allowArray && doc.RootElement.ValueKind == JsonValueKind.Array)
                ? (doc.RootElement.Clone(), null)
                : (default, Problems.Of(400, "invalid_telemetry", "Body must be a JSON object."));
        }
        catch (JsonException)
        {
            return (default, Problems.Of(400, "invalid_json"));
        }
    }

    /// <summary>
    /// Verifies a device-signed message: signature (base64, ES256 DER or RS256) over RFC 8785 JCS of every field except "signature",
    /// with the public key of the client certificate the request arrived with.
    /// </summary>
    public static bool VerifyDeviceSignature(X509Certificate2 cert, JsonElement body)
    {
        if (!body.TryGetProperty("signature", out var sigProp) || sigProp.ValueKind != JsonValueKind.String) return false;
        byte[] sig;
        try { sig = Convert.FromBase64String(sigProp.GetString()!); }
        catch (FormatException) { return false; }

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var p in body.EnumerateObject().Where(p => p.Name != "signature")) p.WriteTo(w);
            w.WriteEndObject();
        }
        var payload = Encoding.UTF8.GetBytes(Jcs.Canonicalize(Encoding.UTF8.GetString(ms.ToArray())));

        using var ec = cert.GetECDsaPublicKey();
        if (ec is not null) return ec.VerifyData(payload, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        using var rsa = cert.GetRSAPublicKey();
        return rsa is not null && rsa.VerifyData(payload, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }
}
