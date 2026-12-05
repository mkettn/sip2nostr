using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Xunit;

namespace Sip2Nostr.Tests;

public class CallerListGateTests
{
    private static CallerListGate GateFor(CallerListConfig config, bool denyUnlisted) =>
        new([new ConfigCallerListProvider(config, denyUnlisted, Serilog.Core.Logger.None)], Serilog.Core.Logger.None);

    [Theory]
    [InlineData("491", CallerStanding.Denied)]
    [InlineData("492", CallerStanding.Allowed)]
    [InlineData("493", CallerStanding.Unlisted)]
    public async Task ClassifiesAgainstBothListsWhenUnlistedIsNotDenied(string number, CallerStanding expected)
    {
        var gate = GateFor(new CallerListConfig { Blacklist = ["+491"], Whitelist = ["+492"] }, denyUnlisted: false);

        Assert.Equal(expected, await gate.ClassifyAsync(number, default));
    }

    [Fact]
    public async Task NonWhitelistedNumberIsDeniedByDefault()
    {
        var gate = GateFor(new CallerListConfig { Whitelist = ["+492"] }, denyUnlisted: true);

        Assert.Equal(CallerStanding.Denied, await gate.ClassifyAsync("493", default));
        Assert.False(await gate.IsAllowedAsync("493", default));
    }

    [Fact]
    public async Task EmptyWhitelistLeavesOtherNumbersUnlistedAndAllowed()
    {
        var gate = GateFor(new CallerListConfig(), denyUnlisted: true);

        Assert.Equal(CallerStanding.Unlisted, await gate.ClassifyAsync("493", default));
        Assert.True(await gate.IsAllowedAsync("493", default));
    }
}
