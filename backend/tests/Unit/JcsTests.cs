using Rdc.Platform.Crypto;

namespace Rdc.UnitTests;

public class JcsTests
{
    // Number vectors from RFC 8785 appendix B / ECMAScript Number.prototype.toString.
    [Theory]
    [InlineData(0d, "0")]
    [InlineData(1d, "1")]
    [InlineData(-1.5d, "-1.5")]
    [InlineData(4.50d, "4.5")]
    [InlineData(2e-3d, "0.002")]
    [InlineData(1e-6d, "0.000001")]
    [InlineData(1e-7d, "1e-7")]
    [InlineData(1e21d, "1e+21")]
    [InlineData(1e20d, "100000000000000000000")]
    [InlineData(1e30d, "1e+30")]
    [InlineData(333333333.33333329d, "333333333.3333333")]
    [InlineData(0.000000000000000000000000001d, "1e-27")]
    [InlineData(9007199254740992d, "9007199254740992")]
    [InlineData(5e-324d, "5e-324")]
    [InlineData(1.7976931348623157e308d, "1.7976931348623157e+308")]
    [InlineData(123456789012345680000d, "123456789012345680000")]
    public void Numbers_follow_ecmascript(double d, string expected) => Assert.Equal(expected, Jcs.FormatNumber(d));

    [Fact]
    public void Keys_sort_by_utf16_code_units_and_strings_escape_minimally()
    {
        const string input = """{"\u20ac":"Euro Sign","\r":"Carriage Return","\ufb33":"Hebrew","1":"One","\ud83d\ude00":"Emoji","\u0080":"Control","\u00f6":"o-umlaut","b":[true,null,{"z":1,"a":"<\/>\u001f"}]}""";
        var expected = "{\"\\r\":\"Carriage Return\",\"1\":\"One\",\"b\":[true,null,{\"a\":\"</>\\u001f\",\"z\":1}],\"\u0080\":\"Control\",\"\u00f6\":\"o-umlaut\",\"\u20ac\":\"Euro Sign\",\"\ud83d\ude00\":\"Emoji\",\"\ufb33\":\"Hebrew\"}";
        Assert.Equal(expected, Jcs.Canonicalize(input));
    }

    [Fact]
    public void Whitespace_and_order_do_not_change_output() =>
        Assert.Equal(Jcs.Canonicalize("""{ "b" : 2, "a" : [ 1.0 , 2 ] }"""), Jcs.Canonicalize("""{"a":[1,2],"b":2.00}"""));
}
