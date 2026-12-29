using Tripfinity.Models.Tables;

namespace Tripfinity.Interfaces;

/// <summary>Builds account links and delivers them to the account holder.</summary>
public interface IAccountNotifier
{
    Task SendConfirmationAsync(User user);
    Task SendPasswordResetAsync(User user);
}
