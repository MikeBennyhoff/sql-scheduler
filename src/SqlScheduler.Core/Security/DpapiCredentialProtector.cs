using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SqlScheduler.Core.Security;

/// <summary>
/// DPAPI, CurrentUser scope — ties every encrypted secret to the identity the
/// Windows Service runs as (the dedicated service account), matching the design
/// decision that credentials never leave that account's reach.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiCredentialProtector : ICredentialProtector
{
    private static readonly byte[] Entropy = "SqlScheduler.v1"u8.ToArray();

    public byte[] Protect(string plaintext) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(plaintext), Entropy, DataProtectionScope.CurrentUser);

    public string Unprotect(byte[] ciphertext) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(ciphertext, Entropy, DataProtectionScope.CurrentUser));
}
