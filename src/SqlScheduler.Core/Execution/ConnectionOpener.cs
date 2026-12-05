using System.Security.Principal;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Core.Execution;

/// <summary>
/// Opens a stored connection. For a Windows account from Settings: Accounts, the service stays on its own local account and
/// only the sign-in to SQL Server is made as that account.
/// INVARIANT: if the account cannot be used, opening FAILS. It never falls back to the service's own account.
/// </summary>
public sealed class ConnectionOpener(ICredentialProtector protector, RunAsAccountRepository? accounts = null)
{
    /// <summary>The connection, not yet open. Open it with <see cref="OpenAsync"/>, never directly.</summary>
    public SqlConnection Create(SqlConnectionProfile profile, string? applicationName = null)
        => new(profile.AuthMode == SqlAuthMode.WindowsAccount
            ? ConnectionStringResolver.ForWindowsAccount(profile, applicationName)
            : ConnectionStringResolver.Resolve(profile, protector, applicationName));

    public async Task OpenAsync(SqlConnection connection, SqlConnectionProfile profile, CancellationToken ct = default)
    {
        if (profile.AuthMode != SqlAuthMode.WindowsAccount)
        {
            await connection.OpenAsync(ct);
            return;
        }
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("A Windows account connection needs Windows.");
        if (accounts is null || profile.RunAsAccountId is not int id)
            throw new InvalidOperationException($"Connection '{profile.Name}' has no Windows account. Edit the connection.");

        using var signedIn = await RunAsSignIn.SignInAsync(id, accounts, protector, ct);
        await WindowsIdentity.RunImpersonatedAsync(signedIn.Token, () => connection.OpenAsync(ct));
    }
}
