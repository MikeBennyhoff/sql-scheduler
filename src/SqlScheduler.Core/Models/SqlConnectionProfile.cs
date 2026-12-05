namespace SqlScheduler.Core.Models;

public enum SqlAuthMode
{
    WindowsIntegrated,
    SqlLogin,
    /// <summary>A Windows account stored under Settings: Accounts.</summary>
    WindowsAccount
}

/// <summary>One row in dbo.SqlConnections — a target SQL Server instance a Tsql job can run against.</summary>
public sealed class SqlConnectionProfile
{
    public int ConnectionId { get; set; }
    public required string Name { get; set; }
    public required string ServerInstance { get; set; }
    public required string Database { get; set; }
    public SqlAuthMode AuthMode { get; set; } = SqlAuthMode.WindowsIntegrated;

    /// <summary>WindowsAccount only.</summary>
    public int? RunAsAccountId { get; set; }

    /// <summary>SqlLogin only.</summary>
    public string? UserName { get; set; }
    /// <summary>SqlLogin only — DPAPI-protected ciphertext, never plaintext. Null for WindowsIntegrated.</summary>
    public byte[]? EncryptedPassword { get; set; }

    /// <summary>Accept the server's certificate without checking it. Off for new connections; a server on this computer is always accepted.</summary>
    public bool TrustServerCertificate { get; set; }

    public DateTime? LastTestedUtc { get; set; }
    public bool? LastTestSucceeded { get; set; }
    public string? LastTestMessage { get; set; }
}
