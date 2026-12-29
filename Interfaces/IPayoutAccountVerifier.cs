using Tripfinity.Models.Data.Response;

namespace Tripfinity.Interfaces;

/// <summary>Confirms with the bank that a payout account belongs to the named person.</summary>
public interface IPayoutAccountVerifier
{
    /// <summary>On success the message carries the account name held by the bank.</summary>
    Task<ServiceResult> VerifyAsync(string accountNumber, string bankCode, string firstName, string lastName);
}
