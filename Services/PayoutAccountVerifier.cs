using Tripfinity.Interfaces;
using Tripfinity.Models.Data.Response;
using Tripfinity.Utilities;

namespace Tripfinity.Services;

public class PayoutAccountVerifier(ICipService cip, ILogger<PayoutAccountVerifier> logger) : IPayoutAccountVerifier
{
    public async Task<ServiceResult> VerifyAsync(string accountNumber, string bankCode, string firstName, string lastName)
    {
        if (accountNumber.Length != 10 || !accountNumber.All(char.IsAsciiDigit))
            return ServiceResult.Fail("Enter a valid 10-digit account number.");

        if (Banks.GetBankName(bankCode) is null)
            return ServiceResult.Fail("Select a valid bank.");

        var enquiry = await cip.AccountEnquiry(accountNumber, bankCode);
        var accountName = enquiry?.Data?.AccountName;

        if (enquiry?.Data?.ResponseCode != "00" || string.IsNullOrWhiteSpace(accountName))
        {
            logger.LogWarning("Payout account name enquiry failed: {Reason}", enquiry?.Message);
            return ServiceResult.Fail("We could not verify that account. Check the details and try again.");
        }

        return NameMatching.Matches(accountName, firstName, lastName)
            ? ServiceResult.Ok(accountName)
            : ServiceResult.Fail("The account name does not match your registered name.");
    }
}
