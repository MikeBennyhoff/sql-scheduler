using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Execution;

public static class ConnectionRules
{
    /// <summary>Whether the server name means this computer. The traffic never leaves it, so its self-made certificate is accepted.</summary>
    public static bool IsLocalServer(string serverInstance)
    {
        var host = serverInstance.Trim();
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) || host.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        host = host.Split('\\', ',')[0].Trim();
        return host.Equals(".", StringComparison.Ordinal) || host.Equals("::1", StringComparison.Ordinal) || host.Equals("127.0.0.1", StringComparison.Ordinal)
            || new[] { "(local)", "localhost", "(localdb)", Environment.MachineName }.Contains(host, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether saving a SQL-login connection needs the password typed again. A stored password is only kept while it goes to the
    /// same server, database and user as before, over a connection no weaker than before; otherwise whoever edits the connection
    /// could send it somewhere else without ever knowing it.
    /// </summary>
    public static bool PasswordMustBeRetyped(SqlConnectionProfile? stored, SqlConnectionProfile edited)
    {
        if (edited.AuthMode != SqlAuthMode.SqlLogin) return false;
        if (stored is null || stored.AuthMode != SqlAuthMode.SqlLogin || stored.EncryptedPassword is null) return true;
        return !Same(stored.ServerInstance, edited.ServerInstance) || !Same(stored.Database, edited.Database)
            || !Same(stored.UserName, edited.UserName) || (edited.TrustServerCertificate && !stored.TrustServerCertificate);
    }

    private static bool Same(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
