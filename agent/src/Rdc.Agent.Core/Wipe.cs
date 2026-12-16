using System.Text.Json.Nodes;

namespace Rdc.Agent.Core;

/// <summary>
/// A signed, twice-approved wipe order (ADR-0026). The order of the steps is the guarantee: nothing is erased unless this is the installed
/// service, the serial number in the order is this laptop's own, and the final notice has been given its time.
/// </summary>
public static class WipeRunner
{
    public static readonly TimeSpan MaxWarning = TimeSpan.FromMinutes(10);

    public static bool IsType(string type) => type is "wipe_return_sanitisation" or "wipe_stolen" or "wipe_customer_requested";

    public static async Task<ExecutionResult> RunAsync(JsonObject payload, bool installedService, string ownSerial,
        Func<string, string, string?, CancellationToken, Task> showNotice, Func<ExecutionResult> erase, TimeProvider clock, CancellationToken ct)
    {
        string? Str(string n) => payload[n] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        if (!installedService) return ExecutionResult.Fail("wipe_not_supported", "not_the_installed_service");
        if (!Guid.TryParse(Str("wipe_id"), out _) || Str("serial_number") is not { } serial) return ExecutionResult.Fail("invalid_payload");
        if (!string.Equals(serial, ownSerial.Trim(), StringComparison.OrdinalIgnoreCase)) return ExecutionResult.Fail("wrong_device");
        if (Str("notice") is { } notice)
        {
            if (notice.Length > 600 || Str("support_contact") is not { Length: <= 200 } support || payload["warning_seconds"] is not JsonValue w
                || !w.TryGetValue<int>(out var seconds) || seconds < 0 || seconds > MaxWarning.TotalSeconds) return ExecutionResult.Fail("invalid_payload");
            try { await showNotice(notice, support, Str("vendor_name"), ct); }
            catch (Exception e) when (e is not OperationCanceledException) { } // nobody signed in, or no desktop: the order still stands
            await Task.Delay(TimeSpan.FromSeconds(seconds), clock, ct);
        }
        return erase();
    }
}
