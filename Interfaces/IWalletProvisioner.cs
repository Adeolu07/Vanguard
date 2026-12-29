using Tripfinity.Models.Tables;

namespace Tripfinity.Interfaces;

/// <summary>Opens the partner wallet for a user who does not have one yet.</summary>
public interface IWalletProvisioner
{
    /// <summary>
    /// Sets <see cref="User.UserWalletId"/> on the tracked entity; the caller saves.
    /// Returns false when the wallet service could not create one. Safe to retry.
    /// </summary>
    Task<bool> EnsureWalletAsync(User user);
}
