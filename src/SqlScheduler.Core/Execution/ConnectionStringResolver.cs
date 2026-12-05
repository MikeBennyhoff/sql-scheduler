using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Core.Execution;

/// <summary>Turns a stored <see cref="SqlConnectionProfile"/> into a live connection string, decrypting the password only in memory, only when needed.</summary>
public static class ConnectionStringResolver
{
    /// <param name="applicationName">Shown in sp_who2 / Activity Monitor on the target, so a DBA can tell which job a session belongs to.</param>
    public static string Resolve(SqlConnectionProfile profile, ICredentialProtector protector, string? applicationName = null)
    {
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = profile.ServerInstance,
            InitialCatalog = profile.Database,
            TrustServerCertificate = profile.TrustServerCertificate || ConnectionRules.IsLocalServer(profile.ServerInstance)
        };
        if (!string.IsNullOrWhiteSpace(applicationName))
            csb.ApplicationName = applicationName.Length > 128 ? applicationName[..128] : applicationName;

        // A plain connection string would sign in as the SERVICE account. Refuse: only ConnectionOpener can use another account.
        if (profile.AuthMode == SqlAuthMode.WindowsAccount)
            throw new InvalidOperationException($"Connection '{profile.Name}' signs in with a saved Windows account, which this action does not support yet.");

        if (profile.AuthMode == SqlAuthMode.WindowsIntegrated)
        {
            csb.IntegratedSecurity = true;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(profile.UserName) || profile.EncryptedPassword is null)
                throw new InvalidOperationException($"Connection '{profile.Name}' is set to SQL login but has no username/password stored.");
            csb.UserID = profile.UserName;
            csb.Password = protector.Unprotect(profile.EncryptedPassword);
        }

        return csb.ConnectionString;
    }

    /// <summary>
    /// For <see cref="ConnectionOpener"/> only: the string must be opened while signed in as the account. No pooling and no silent
    /// reconnect, either of which would happen outside that sign-in.
    /// </summary>
    internal static string ForWindowsAccount(SqlConnectionProfile profile, string? applicationName)
    {
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = profile.ServerInstance,
            InitialCatalog = profile.Database,
            TrustServerCertificate = profile.TrustServerCertificate || ConnectionRules.IsLocalServer(profile.ServerInstance),
            IntegratedSecurity = true, Pooling = false, ConnectRetryCount = 0
        };
        if (!string.IsNullOrWhiteSpace(applicationName))
            csb.ApplicationName = applicationName.Length > 128 ? applicationName[..128] : applicationName;
        return csb.ConnectionString;
    }
}
