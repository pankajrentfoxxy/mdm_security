using Rdc.Modules.Commands;
using Rdc.Platform;

namespace Rdc.UnitTests;

public sealed class WipeTests
{
    /// <summary>Nothing can be erased until the operator names the laptop (ADR-0026). Checked before anything else, so no database is needed.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" , ", false)]
    [InlineData("SN-10", false)]
    [InlineData("SN-9, sn-1", true)]
    [InlineData("*", true)]
    public async Task Only_listed_serial_numbers_can_be_wiped(string? allowed, bool passesGate)
    {
        var device = new DeviceRef(Guid.NewGuid(), "RF-1", "SN-1", "Dell", "Latitude", "in_stock", Guid.NewGuid());
        var c = new Command { Type = Wipes.Return, Payload = "{}", Reason = "erase before next rental", Nonce = "n" };
        var denied = await Wipes.CheckAsync(null!, c, device, null, null, allowed, false, TimeProvider.System, TestContext.Current.CancellationToken);
        Assert.Equal(passesGate ? "plan_does_not_include_recover" : "wipe_not_enabled", denied!.Value.Code);
    }

    [Fact]
    public void Every_wipe_type_is_destructive_and_needs_two_approvers()
    {
        var wipes = Catalogue.Types.Values.Where(t => Wipes.IsType(t.Type)).ToList();
        Assert.Equal(3, wipes.Count);
        Assert.All(wipes, t => Assert.Equal((Sensitivity.Destructive, 2), (t.Sensitivity, Catalogue.ApprovalsRequired(t.Sensitivity))));
        Assert.Equal(wipes.Count, Catalogue.Types.Values.Count(t => t.Sensitivity == Sensitivity.Destructive));
    }
}
