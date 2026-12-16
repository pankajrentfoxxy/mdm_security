using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Rdc.Contracts;
using Rdc.Modules.Devices;
using Rdc.Modules.Security;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.UnitTests;

/// <summary>ADR-0025: who may see positions, where webhooks may go, what a CSV may contain, and how compliance is counted.</summary>
public sealed class TrackingTests
{
    [Fact]
    public void Only_the_security_roles_can_see_locations() =>
        Assert.Equal([Role.SecurityAdmin, Role.SecurityApprover],
            Enum.GetValues<Role>().Where(r => Rbac.Allows([r], Permission.LocationRead)).OrderBy(r => r.ToString()));

    [Theory]
    [InlineData("127.0.0.1", false), InlineData("10.1.2.3", false), InlineData("172.16.0.1", false), InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false), InlineData("169.254.169.254", false), InlineData("100.64.0.1", false), InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false), InlineData("255.255.255.255", false), InlineData("::1", false), InlineData("::", false)]
    [InlineData("fe80::1", false), InlineData("fd00::1", false), InlineData("ff02::1", false), InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:169.254.169.254", false), InlineData("64:ff9b::7f00:1", false), InlineData("2002:7f00:1::", false), InlineData("2001::1", false)]
    [InlineData("8.8.8.8", true), InlineData("172.32.0.1", true), InlineData("2606:4700:4700::1111", true)]
    public void Webhooks_only_reach_public_addresses(string ip, bool ok) => Assert.Equal(ok, PublicHttp.IsPublic(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("https://hooks.example.com/x?y=1", true)]
    [InlineData("http://hooks.example.com/x", false), InlineData("https://127.0.0.1/x", false), InlineData("https://localhost/x", false)]
    [InlineData("https://[::1]/x", false), InlineData("https://u:p@hooks.example.com/", false), InlineData("https://hooks.example.com:8443/", false)]
    [InlineData("file:///etc/passwd", false), InlineData("", false), InlineData(null, false)]
    public void Webhook_targets_are_https_host_names_on_443(string? url, bool ok) => Assert.Equal(ok, PublicHttp.Parse(url) is not null);

    [Fact]
    public void Csv_import_reads_quotes_and_names_the_line_of_each_problem()
    {
        var (rows, errors) = FleetEndpoints.Parse(
            "﻿Serial_Number,asset_id,manufacturer,model,business_critical\r\n sn1 ,A-1,\"Dell, Inc.\",Latitude,yes\r\nsn2,A-2,HP,\"840 \"\"G8\"\"\",\r\n");
        Assert.Empty(errors);
        Assert.Equal(new FleetEndpoints.Row(2, "A-1", "SN1", "Dell, Inc.", "Latitude", true), rows[0]);
        Assert.Equal("840 \"G8\"", rows[1].Model);

        (_, errors) = FleetEndpoints.Parse("asset_id,serial_number,manufacturer,model\nA-1,S1,HP,840\nA-1,S2,HP,840\nA-3,s1,HP,840\n,S4,HP,840\nA-5,S5\n");
        Assert.Equal([(5, "invalid_device"), (6, "wrong_column_count"), (3, "duplicate_asset_in_file"), (4, "duplicate_serial_in_file")],
            errors.Select(e => (e.Line, e.Code)));
        Assert.Equal("missing_column", FleetEndpoints.Parse("asset_id,serial_number\nA,B").Errors.Single().Code);
        Assert.Equal("unknown_column", FleetEndpoints.Parse("asset_id,serial_number,manufacturer,model,owner\n").Errors.Single().Code);
        Assert.Equal("empty_file", FleetEndpoints.Parse("\n").Errors.Single().Code);
    }

    [Theory]
    [InlineData("=HYPERLINK(1)", "\"'=HYPERLINK(1)\""), InlineData("+1", "\"'+1\""), InlineData("a\"b", "\"a\"\"b\""), InlineData(null, "\"\"")]
    public void Csv_cells_are_quoted_and_never_formulas(string? value, string cell) => Assert.Equal(cell, CsvCell.Of(value));

    [Fact]
    public void Compliance_never_guesses()
    {
        var now = DateTimeOffset.Parse("2026-12-16T00:00:00Z", CultureInfo.InvariantCulture);
        var os = new OsSupportOptions();
        static JsonObject Inv(string c, string d) => new()
        {
            ["secure_boot"] = "enabled",
            ["bitlocker_volumes"] = new JsonArray(new JsonObject { ["protection"] = c }, new JsonObject { ["protection"] = d }),
            ["posture"] = new JsonObject { ["defender_realtime"] = "on", ["firewall"] = "unknown", ["last_update_installed_at"] = "2026-10-01T00:00:00Z" },
        };
        Assert.Equal(new bool?[] { true, true, null, true, true, false }, FleetEndpoints.Checks(Inv("on", "on"), "10.0.22631.1", os, now));
        Assert.False(FleetEndpoints.Checks(Inv("unknown", "off"), null, os, now)[0]);
        Assert.Null(FleetEndpoints.Checks(Inv("unknown", "on"), null, os, now)[0]);
        Assert.All(FleetEndpoints.Checks(null, null, os, now), c => Assert.Null(c));
    }
}
