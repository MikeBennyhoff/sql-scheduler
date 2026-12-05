using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Tests;

public class ConnectionAdviceTests
{
    [Fact]   // bug repro: this message sent people looking for a domain problem
    public void Untrusted_domain_on_the_schedulers_own_account_says_to_choose_a_Windows_account()
    {
        var text = ConnectionAdvice.Explain(SqlAuthMode.WindowsIntegrated,
            "Login failed. The login is from an untrusted domain and cannot be used with Integrated authentication.");
        Assert.StartsWith("The scheduler's own account", text);
        Assert.Contains("choose Windows account", text);
        Assert.Contains("untrusted domain", text);   // the real message is kept
    }

    [Fact]
    public void A_refused_SQL_login_is_not_explained_as_a_Windows_account()
        => Assert.StartsWith("The server refused the SQL login", ConnectionAdvice.Explain(SqlAuthMode.SqlLogin, "Login failed for user 'x'."));

    [Fact]
    public void An_unknown_error_is_left_as_it_is() => Assert.Equal("Something else.", ConnectionAdvice.Explain(SqlAuthMode.SqlLogin, "Something else."));
}
