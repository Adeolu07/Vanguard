using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Tables;

namespace Tripfinity.Interfaces;

/// <summary>Moves a marshal's earnings from their wallet to their bank account, at most once per request.</summary>
public interface ICashOutService
{
    Task<ServiceResult> CashOutAsync(int marshalId, decimal amount);

    /// <summary>Cash-outs whose outcome is unknown, oldest first, with the marshal loaded.</summary>
    Task<List<Transaction>> GetHeldAsync();

    /// <summary>The bank received the money. Nothing moves.</summary>
    Task<ServiceResult> ConfirmPaidAsync(int cashOutId, int adminId);

    /// <summary>The bank did not receive the money. Reverses the wallet debit.</summary>
    Task<ServiceResult> RefundAsync(int cashOutId, int adminId);

    /// <summary>The wallet was never debited, or was already refunded. Nothing moves.</summary>
    Task<ServiceResult> CloseAsync(int cashOutId, int adminId);
}
