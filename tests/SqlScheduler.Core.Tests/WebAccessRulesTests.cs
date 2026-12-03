using System.Runtime.Versioning;
using System.Security.Principal;
using SqlScheduler.Core.Security;
using Xunit;

namespace SqlScheduler.Core.Tests;

[SupportedOSPlatform("windows")]
public class WebAccessRulesTests
{
    private static readonly SecurityIdentifier Admins = new("S-1-5-32-544");
    private static readonly SecurityIdentifier Users = new("S-1-5-32-545");
    private static readonly SecurityIdentifier Someone = new("S-1-5-21-1-2-3-1001");

    [Fact]
    public void Only_a_listed_user_or_group_is_allowed()
    {
        var allowed = new HashSet<SecurityIdentifier> { Admins };
        Assert.True(WebAccessRules.IsAllowed(Someone, [Users, Admins], allowed));
        Assert.False(WebAccessRules.IsAllowed(Someone, [Users], allowed));
        Assert.True(WebAccessRules.IsAllowed(Someone, [], new HashSet<SecurityIdentifier> { Someone }));
        Assert.False(WebAccessRules.IsAllowed(null, [Admins], allowed));
        Assert.False(WebAccessRules.IsAllowed(Someone, [Users], new HashSet<SecurityIdentifier>()));
    }

    [Theory]
    [InlineData("http://localhost:5299", true)]
    [InlineData("http://127.0.0.1:5299", true)]
    [InlineData("http://[::1]:5299", true)]
    [InlineData("https://0.0.0.0:443", true)]
    [InlineData("http://0.0.0.0:5299", false)]
    [InlineData("http://[::]:5299", false)]
    [InlineData("http://10.0.0.5:5299", false)]
    [InlineData("http://*:5299", false)]
    public void Plain_http_is_loopback_only(string address, bool safe)
        => Assert.Equal(safe, WebAccessRules.UnsafeAddress([address]) is null);
}
