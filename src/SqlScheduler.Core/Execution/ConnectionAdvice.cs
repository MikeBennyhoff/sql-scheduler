using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Execution;

/// <summary>Says in plain words what to do about a failed connection, and keeps SQL Server's own message after it.</summary>
public static class ConnectionAdvice
{
    public static string Explain(SqlAuthMode mode, string message)
    {
        var advice = Advice(mode, message);
        return advice is null ? message : $"{advice} (SQL Server said: {message})";
    }

    private static string? Advice(SqlAuthMode mode, string message)
    {
        bool Has(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);

        if (Has("untrusted domain") && mode == SqlAuthMode.WindowsIntegrated)
            return "The scheduler's own account exists only on this computer, so that server does not know it. Edit the connection and choose Windows account.";
        if (Has("certificate chain") || Has("certificate's CN") || Has("SSL Provider"))
            return "The server's certificate is not trusted by this computer. If you know the server, edit the connection and tick \"Trust this server's certificate\".";
        if (Has("network-related or instance-specific"))
            return "The server could not be reached. Check the server name, that SQL Server is running, and that a firewall allows it.";
        if (Has("Cannot open database"))
            return "The server accepted the sign-in but not the database. Check the database name and that this account may open it.";
        if (Has("Login failed"))
            return mode == SqlAuthMode.SqlLogin
                ? "The server refused the SQL login. Check the user name and password, and that the server allows SQL logins."
                : "The server refused this account. It needs a login on that server.";
        return null;
    }
}
