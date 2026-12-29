using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Tables;

namespace Tripfinity.Interfaces;

/// <summary>Lets an admin settle booking money whose outcome is unknown.</summary>
public interface IHeldRefundService
{
    /// <summary>Oldest first, with the wallet owner loaded.</summary>
    Task<List<Transaction>> GetHeldAsync();

    /// <summary>It never happened: move the money now.</summary>
    Task<ServiceResult> SendAsync(int id, int adminId);

    /// <summary>It already happened. Nothing moves.</summary>
    Task<ServiceResult> ConfirmAsync(int id, int adminId);

    /// <summary>Nothing is owed, or it is being written off. Nothing moves. Not for refunds owed to passengers.</summary>
    Task<ServiceResult> CloseAsync(int id, int adminId);
}
