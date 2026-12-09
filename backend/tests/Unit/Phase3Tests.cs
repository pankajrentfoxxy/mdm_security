using System.Text;
using Rdc.Modules.Notices;
using Rdc.Platform;
using Rdc.Platform.Security;

namespace Rdc.UnitTests;

public sealed class ErpSignatureTests
{
    private const string Secret = "unit-test-secret-0123456789abcdef0123";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"message_id":"x"}""");

    [Fact]
    public void Valid_signature_verifies_and_any_change_breaks_it()
    {
        var now = DateTimeOffset.UtcNow;
        var ts = now.ToUnixTimeSeconds();
        var sig = ErpSignature.Sign(Secret, ts, "POST", "/v1/erp/events", Body);
        var t = ts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(ErpSignature.Verify([Secret], t, sig, "POST", "/v1/erp/events", Body, now));
        Assert.False(ErpSignature.Verify([Secret], t, sig, "POST", "/v1/erp/events", Encoding.UTF8.GetBytes("""{"message_id":"y"}"""), now));
        Assert.False(ErpSignature.Verify([Secret], t, sig, "GET", "/v1/erp/events", Body, now));
        Assert.False(ErpSignature.Verify([Secret], t, sig, "POST", "/v1/devices", Body, now));
        Assert.False(ErpSignature.Verify([Secret], (ts + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), sig, "POST", "/v1/erp/events", Body, now));
        Assert.False(ErpSignature.Verify([Secret], t, null, "POST", "/v1/erp/events", Body, now));
        Assert.False(ErpSignature.Verify([Secret], t, sig, "POST", "/v1/erp/events", Body, now.AddMinutes(6))); // stale
        Assert.True(ErpSignature.Verify(["old-secret-old-secret-old-secret-00", Secret], t, sig, "POST", "/v1/erp/events", Body, now)); // rotation
    }

    /// <summary>Same vector as erp-adapter/crm-module/test/module.test.ts: CRM and RDC sign identically.</summary>
    [Fact]
    public void Matches_the_crm_module_test_vector() =>
        Assert.Equal("v1=25f90ca917cf4253010c0d5f03223bd6564077b4e42448e7e9f4fce520b13404",
            ErpSignature.Sign("shared-vector-secret-0123456789abcdef", 1765275600, "POST", "/v1/erp/events", Encoding.UTF8.GetBytes("""{"a":1}""")));
}

public sealed class NoticePlaceholderTests
{
    [Fact]
    public void Only_known_placeholders_are_allowed_and_rendered_from_server_data()
    {
        Assert.Null(Placeholders.Invalid("Device {asset_id}, contract {contract_id}, call {support_contact}, {customer_name}"));
        Assert.Equal("amount_due", Placeholders.Invalid("Pay {amount_due}"));
        var text = Placeholders.Render("{customer_name}: {asset_id} on {contract_id}. Call {support_contact}.",
            new NoticeContext("TTSPL0001", "Globex", "SO0913", null), "support@rentfoxxy.test");
        Assert.Equal("Globex: TTSPL0001 on SO0913. Call support@rentfoxxy.test.", text);
    }
}
