namespace SqlScheduler.Core.Security;

public static class MailRules
{
    /// <summary>A user name and password must never cross the network unencrypted.</summary>
    public static string? Problem(bool enabled, bool enableSsl, string? userName)
        => enabled && !enableSsl && !string.IsNullOrWhiteSpace(userName)
            ? "Email is turned off: Smtp:UserName is set but Smtp:EnableSsl is false, which would send the password unencrypted. Turn EnableSsl on, or remove the user name."
            : null;
}
