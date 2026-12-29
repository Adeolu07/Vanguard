using Microsoft.Extensions.Logging.Abstractions;
using Tripfinity.Services;

namespace Tripfinity.Tests;

public class WalletOutageTests
{
    [Fact]
    public async Task A_throwing_wallet_client_defers_the_wallet_instead_of_failing()
    {
        using var db = new TestDatabase();
        var user = await db.AddUserAsync("rider@example.com", "CorrectHorse1", walletId: null);
        var provisioner = new WalletProvisioner(new UnusedWalletService(), NullLogger<WalletProvisioner>.Instance);

        Assert.False(await provisioner.EnsureWalletAsync(user)); // UnusedWalletService throws
        Assert.Null(user.UserWalletId);
    }
}
