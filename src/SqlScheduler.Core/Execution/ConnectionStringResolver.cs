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
}
