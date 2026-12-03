using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;
using Xunit;

namespace SqlScheduler.Core.Tests;

public class ConnectionRulesTests
{
    private static SqlConnectionProfile Profile(string server = "db1", string database = "d", string user = "u", bool trust = false) => new()
    {
        Name = "n", ServerInstance = server, Database = database, AuthMode = SqlAuthMode.SqlLogin, UserName = user,
        EncryptedPassword = [1], TrustServerCertificate = trust
    };

    [Fact]
    public void A_stored_password_is_kept_only_for_the_same_target()
    {
        Assert.False(ConnectionRules.PasswordMustBeRetyped(Profile(), Profile("DB1")));
        Assert.False(ConnectionRules.PasswordMustBeRetyped(Profile(trust: true), Profile(trust: false)));
        Assert.True(ConnectionRules.PasswordMustBeRetyped(Profile(), Profile("elsewhere")));
        Assert.True(ConnectionRules.PasswordMustBeRetyped(Profile(), Profile(database: "other")));
        Assert.True(ConnectionRules.PasswordMustBeRetyped(Profile(), Profile(user: "sa")));
        Assert.True(ConnectionRules.PasswordMustBeRetyped(Profile(), Profile(trust: true)));
        Assert.True(ConnectionRules.PasswordMustBeRetyped(null, Profile()));
    }

    [Theory]
    [InlineData(@".\SQLEXPRESS", true)]
    [InlineData("localhost,1433", true)]
    [InlineData("tcp:127.0.0.1,1433", true)]
    [InlineData("(local)", true)]
    [InlineData(@"db1\SQLEXPRESS", false)]
    [InlineData("localhost.example.com", false)]
    public void Only_this_computer_is_trusted_without_asking(string server, bool local)
        => Assert.Equal(local, ConnectionRules.IsLocalServer(server));

    [Fact]
    public void Mail_credentials_need_encryption()
    {
        Assert.NotNull(MailRules.Problem(true, false, "user"));
        Assert.Null(MailRules.Problem(true, false, ""));
        Assert.Null(MailRules.Problem(true, true, "user"));
        Assert.Null(MailRules.Problem(false, false, "user"));
    }
}
