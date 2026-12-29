using Tripfinity.Interfaces;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Tables;

namespace Tripfinity.Services;

public class WalletProvisioner(IWalletService wallets, ILogger<WalletProvisioner> logger) : IWalletProvisioner
{
    public async Task<bool> EnsureWalletAsync(User user)
    {
        if (!string.IsNullOrWhiteSpace(user.UserWalletId)) return true;

        CreateWalletResponse? response = null;
        try
        {
            response = await wallets.CreateWalletAsync(new CreateWalletRequest
            {
                FirstName = user.FirstName,
                LastName = user.LastName,
                CustomerAlias = user.Email
            });
        }
        catch (Exception ex)
        {
            // The client throws when it cannot even authenticate with the wallet service.
            logger.LogError(ex, "Wallet service unreachable while creating a wallet for user {UserId}", user.Id);
        }

        var walletId = response?.AccountDetails?.CustomerId;
        if (response?.ResponseHeader?.ResponseCode != "00" || string.IsNullOrEmpty(walletId))
        {
            logger.LogWarning("Wallet creation deferred for user {UserId}: {Code} - {Message}", user.Id,
                response?.ResponseHeader?.ResponseCode, response?.ResponseHeader?.ResponseMessage);
            return false;
        }

        user.UserWalletId = walletId;
        logger.LogInformation("Wallet created for user {UserId}", user.Id);
        return true;
    }
}
