using System.Net;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using TransactionDetails = Tripfinity.Models.Data.Requests.TransactionDetails;

namespace Tripfinity.Interfaces;

public interface IFastChannelService
{
    /// <summary>Response code used when a payout never left this app, so it is safe to refund.</summary>
    const string NotSentCode = "NOT_SENT";

    Task<(HttpStatusCode StatusCode,FcAuthRes? Response)> Authentication(FcAuthReq request);
    Task<(HttpStatusCode StatusCode,FcSinglePostRes? Response)> SinglePostAsync(TransactionDetails details);
}