using Serilog;
using Sip2Nostr.CallerList;
using Sip2Nostr.Config;
using Xunit;

namespace Sip2Nostr.Tests;

public class CallerListGateTests
{
    private static CallerListGate GateFor(CallerListConfig config, bool denyUnlisted) =>
        new([new ConfigCallerListProvider(config, denyUnlisted, Serilog.Core.Logger.None)], Serilog.Core.Logger.None);

    [Fact]
    public async Task BlacklistedNumberIsDenied()
    {
        var gate = GateFor(new CallerListConfig { Blacklist = ["+491"] }, denyUnlisted: false);

        Assert.Equal(CallerStanding.Denied, await gate.ClassifyAsync("491", default));
        Assert.False(await gate.IsAllowedAsync("491", default));
    }

    [Fact]
    public async Task WhitelistedNumberIsAllowed()
    {
        var gate = GateFor(new CallerListConfig { Whitelist = ["+492"] }, denyUnlisted: false);

        Assert.Equal(CallerStanding.Allowed, await gate.ClassifyAsync("492", default));
    }

    [Fact]
    public async Task NumberOnNeitherListIsUnlistedWhenWhitelistIsEmpty()
    {
        var gate = GateFor(new CallerListConfig(), denyUnlisted: true);

        Assert.Equal(CallerStanding.Unlisted, await gate.ClassifyAsync("493", default));
        Assert.True(await gate.IsAllowedAsync("493", default));
    }

    [Fact]
    public async Task NonWhitelistedNumberIsDeniedByDefault()
    {
        var gate = GateFor(new CallerListConfig { Whitelist = ["+492"] }, denyUnlisted: true);

        Assert.Equal(CallerStanding.Denied, await gate.ClassifyAsync("493", default));
    }

    [Fact]
    public async Task NonWhitelistedNumberIsUnlistedWhenHeldInstead()
    {
        var gate = GateFor(new CallerListConfig { Whitelist = ["+492"], Blacklist = ["+491"] }, denyUnlisted: false);

        Assert.Equal(CallerStanding.Unlisted, await gate.ClassifyAsync("493", default));
        Assert.Equal(CallerStanding.Denied, await gate.ClassifyAsync("491", default));
    }
}
