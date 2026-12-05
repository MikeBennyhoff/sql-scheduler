using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Core.Execution;

/// <summary>A saved account that Windows has just accepted. Dispose it to close the sign-in.</summary>
public sealed record SignedInAccount(string Label, string UserName, string User, string? Domain, string Password, SafeAccessTokenHandle Token) : IDisposable
{
    public void Dispose() => Token.Dispose();
    public override string ToString() => Label;   // never the password, should this reach a log
}

/// <summary>
/// Signs a saved account in, for a connection or a job. INVARIANT: throws when the account cannot be used - the caller must never
/// carry on as the service's own account. Refused sign-ins are limited so the account is not locked.
/// </summary>
[SupportedOSPlatform("windows")]
public static class RunAsSignIn
{
    // one Windows sign-in at a time, so jobs starting together cannot run past the try limit
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public static async Task<SignedInAccount> SignInAsync(int accountId, RunAsAccountRepository accounts, ICredentialProtector protector,
        CancellationToken ct = default)
    {
        var account = await accounts.GetAsync(accountId)
            ?? throw new InvalidOperationException("The saved Windows account chosen here no longer exists or was replaced. Choose it again.");
        var userName = protector.Unprotect(account.EncryptedUserName);
        var parts = AccountNames.Split(userName)
            ?? throw new InvalidOperationException($"The saved user name of '{account.Label}' is not DOMAIN\\name or name@domain.");
        var password = protector.Unprotect(account.EncryptedPassword);
        var userKey = AccountNames.UserKey(userName);

        await OneAtATime.WaitAsync(ct);
        try
        {
            if (!await accounts.TryReserveAttemptAsync(userKey))
                throw new InvalidOperationException($"Sign-in as '{account.Label}' is paused for {(int)AccountNames.FailureWindow.TotalMinutes} minutes after refused tries, so the account is not locked.");

            if (!RunAsTester.TrySignIn(parts.User, parts.Domain, password, out var token))
            {
                var code = Marshal.GetLastWin32Error();
                token.Dispose();
                if (code is 1326 or 1909) await accounts.MarkRefusedAsync(userKey);
                else await accounts.ReleaseAttemptAsync(userKey);
                throw new InvalidOperationException($"Windows sign-in as '{account.Label}' failed: {RunAsTester.Reason(code)}");
            }
            await accounts.ReleaseAttemptAsync(userKey);   // it worked: give back this try only
            return new SignedInAccount(account.Label, userName, parts.User, parts.Domain, password, token);
        }
        finally { OneAtATime.Release(); }
    }
}
