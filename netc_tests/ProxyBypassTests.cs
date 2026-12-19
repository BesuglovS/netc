using NetcShared;
using Xunit;

namespace NetcTests;

public sealed class ProxyBypassTests
{
    [Fact]
    public void AddLocal_AddsAllLocalRules_AndIsIdempotent()
    {
        string once = ProxyBypass.AddLocal(null);
        string twice = ProxyBypass.AddLocal(once);

        Assert.Equal(once, twice);
        string[] rules = once.Split(';');
        Assert.Contains("10.*", rules);
        Assert.Contains("192.168.*", rules);
        Assert.Contains("172.16.*", rules);
        Assert.Contains("172.31.*", rules);
        Assert.Contains("localhost", rules);
        Assert.Contains("<local>", rules);
        Assert.Contains("*.local", rules);
    }

    [Fact]
    public void AddLocal_PreservesUserOverride()
    {
        string result = ProxyBypass.AddLocal("corp.local; 10.1.2.3 ");
        string[] rules = result.Split(';');

        Assert.Contains("corp.local", rules);
        Assert.Contains("10.1.2.3", rules);
        Assert.Contains("10.*", rules);
    }

    [Fact]
    public void RemoveLocal_LeavesOnlyUserRules()
    {
        string merged = ProxyBypass.AddLocal("corp.local;10.*");

        Assert.Equal("corp.local", ProxyBypass.RemoveLocal(merged));
        Assert.Null(ProxyBypass.RemoveLocal(ProxyBypass.AddLocal(null)));
        Assert.Null(ProxyBypass.RemoveLocal(null));
    }

    [Fact]
    public void LocalPrivateAddresses_AreNotBlockedBySiteFilter()
    {
        Assert.False(SiteFilterCore.IsBlocked(SiteFilterMode.Whitelist, new[] { "example.com" }, "10.12.114.100"));
        Assert.False(SiteFilterCore.IsBlocked(SiteFilterMode.Blacklist, new[] { "10.12.114.100" }, "10.12.114.100"));
    }
}
