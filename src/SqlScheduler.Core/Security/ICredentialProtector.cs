namespace SqlScheduler.Core.Security;

/// <summary>
/// Encrypts/decrypts SQL-login passwords at rest. Production implementation uses DPAPI
/// scoped to the service account (CurrentUser scope, since the service runs as a
/// dedicated account) — never plaintext in the jobs database.
/// </summary>
public interface ICredentialProtector
{
    byte[] Protect(string plaintext);
    string Unprotect(byte[] ciphertext);
}
