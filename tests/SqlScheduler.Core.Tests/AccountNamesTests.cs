using SqlScheduler.Core.Security;

namespace SqlScheduler.Core.Tests;

public class AccountNamesTests
{
    [Theory]
    [InlineData(@"CORP\jane", "jane", "CORP")]
    [InlineData("jane@corp.com", "jane@corp.com", null)]
    public void Reads_both_ways_of_writing_a_domain_account(string typed, string user, string? domain)
        => Assert.Equal((user, domain), AccountNames.Split(typed));

    [Theory]
    [InlineData("jane")]
    [InlineData("")]
    [InlineData(@"CORP\")]
    [InlineData(@"\jane")]
    [InlineData("jane@")]
    public void Refuses_a_name_without_a_domain(string typed) => Assert.Null(AccountNames.Split(typed));

    [Theory]
    [InlineData(@" corp\jane ")]
    [InlineData(@"corp.com\JANE")]
    [InlineData("jane@corp.com")]
    public void Every_spelling_of_a_user_shares_one_count(string other)
        => Assert.Equal(AccountNames.UserKey(@"CORP\Jane"), AccountNames.UserKey(other));

    [Fact]
    public void Only_the_saved_password_matches()
    {
        Assert.True(AccountNames.PasswordMatches("Secret1", "Secret1"));
        Assert.False(AccountNames.PasswordMatches("secret1", "Secret1"));
        Assert.False(AccountNames.PasswordMatches(null, "Secret1"));
    }
}
