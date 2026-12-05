namespace SqlScheduler.Core.Data;

/// <summary>
/// A connection or job was saved with a Run as account id that no longer exists: the account was replaced (new password,
/// new id) or removed after its password was checked on the page. Nothing was saved; the person must choose the account again.
/// </summary>
public sealed class RunAsAccountGoneException(int accountId)
    : InvalidOperationException($"Run as account {accountId} no longer exists. Choose the account again and type its password.")
{
    public int AccountId { get; } = accountId;
}
