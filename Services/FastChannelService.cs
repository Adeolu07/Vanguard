using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Tripfinity.Interfaces;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Utilities;
using Newtonsoft.Json;
using TransactionDetails = Tripfinity.Models.Data.Requests.TransactionDetails;

namespace Tripfinity.Services;

public class FastChannelService : IFastChannelService
{
    private readonly HttpClient _client;
    private readonly ILogger<FastChannelService> _logger;
    private readonly IConfiguration _config;
    private readonly ExternalTokenStore _tokenStore;

    public FastChannelService(
        HttpClient client,
        ILogger<FastChannelService> logger,
        IConfiguration config,
        ExternalTokenStore tokenStore)
    {
        _client = client;
        _logger = logger;
        _config = config;
        _tokenStore = tokenStore;
    }
    
    /// <summary>
    /// Calls the FastChannel Authentication endpoint using the client
    /// credential stored in configuration. Used when no unexpired token
    /// is found in cache or in the token store table.
    /// </summary>

    private async Task<ExternalTokenStore.ExternalApiCredential> AcquireCredentialAsync()
    {
        var authRequest = new FcAuthReq
        {
            Username = _config["FastChannel:Username"]!,
            Password = _config["FastChannel:Password"]!
        };

        var json = JsonConvert.SerializeObject(authRequest);
        var res = await _client.PostAsync("Authentication",
            new StringContent(json, Encoding.UTF8, "application/json"));
        var rawContent = await res.Content.ReadAsStringAsync();

        _logger.LogInformation("FastChannel authentication response [Status={StatusCode}]",
            (int)res.StatusCode);

        if (!res.IsSuccessStatusCode)
        {
            _logger.LogError("FastChannel authentication failed [Status={StatusCode}]", (int)res.StatusCode);
            throw new InvalidOperationException("FastChannel authentication failed.");
        }

        var parsed = JsonConvert.DeserializeObject<FcAuthRes>(rawContent);

        if (parsed?.ResponseHeader.ResponseCode != "00" || string.IsNullOrWhiteSpace(parsed.Token))
        {
            _logger.LogError("FastChannel authentication unsuccessful: {ResponseCode} {ResponseMessage}",
                parsed?.ResponseHeader.ResponseCode, parsed?.ResponseHeader.ResponseMessage);
            throw new InvalidOperationException("FastChannel authentication not successful.");
        }

        var expiry = DateTime.TryParse(parsed.ExpiryDate, out var expiryDate)
            ? expiryDate
            : DateTime.Now.AddYears(1);

        return new ExternalTokenStore.ExternalApiCredential(parsed.Token, parsed.Key ?? string.Empty, expiry);
    }

    public async Task<(HttpStatusCode StatusCode, FcAuthRes? Response)> Authentication(FcAuthReq request)
    {
        try
        {
            var req = JsonConvert.SerializeObject(request);
            var res = await _client.PostAsync("Authentication",
                new StringContent(req, Encoding.UTF8, "application/json"));
            var rawContent = await res.Content.ReadAsStringAsync();
            _logger.LogInformation("Authentication response [Status={StatusCode}]", (int)res.StatusCode);

            var response = JsonConvert.DeserializeObject<FcAuthRes>(rawContent);

            if (response is null)
            {
                _logger.LogError("Failed to deserialize the FastChannel authentication response");
                return (res.StatusCode, FailedAuth($"FastChannel returned HTTP {(int)res.StatusCode}."));
            }

            _logger.LogInformation("FastChannel authentication successful");
            return (res.StatusCode, response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FastChannel authentication error");
            return (HttpStatusCode.BadGateway, FailedAuth("FastChannel is unavailable."));
        }
    }
    
    public async Task<(HttpStatusCode StatusCode, FcSinglePostRes? Response)> SinglePostAsync(
        TransactionDetails details)
    {
        try
        {
            var credential =
                await _tokenStore.GetCredentialAsync(ExternalTokenStore.Providers.FastChannel, AcquireCredentialAsync);
            
            var (statusCode, response) = await TrySinglePostAsync(details, credential);

            if (response?.ResponseHeader.ResponseCode == "01")
            {
                _logger.LogWarning("FastChannel SinglePost returned obsolete token; refreshing credential and retrying once.");
                credential = await _tokenStore.GetCredentialAsync(
                    ExternalTokenStore.Providers.FastChannel,
                    AcquireCredentialAsync,
                    forceRefresh: true);

                return await TrySinglePostAsync(details, credential);
            }

            return (statusCode, response);
        }
        catch (Exception ex)
        {
            // Sending has its own handler, so only a failed sign-in ends up here.
            _logger.LogError(ex, "Single Post error");
            return (HttpStatusCode.BadGateway,
                FailedSinglePost("FastChannel is unavailable.", IFastChannelService.NotSentCode));
        }
    }
    
    private async Task<(HttpStatusCode StatusCode, FcSinglePostRes? Response)> TrySinglePostAsync(
            TransactionDetails details,
            ExternalTokenStore.ExternalApiCredential credential)
        {
            try
            {
                var merchantId = _config["FastChannel:MerchantId"]!;
                // Unique per attempt: a repeated reference could be mistaken for an earlier payout.
                var traceId = $"TRC-{Guid.NewGuid().ToString("N")[..20].ToUpperInvariant()}";
                var timestamp = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var signature = ComputeSha512Hex(merchantId + traceId + timestamp + credential.Key);

                var request = new FcSinglePostReq
                {
                    TraceId = traceId,
                    Timestamp = timestamp,
                    Signature = signature,
                    TransactionDetails = details
                };

                _client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", credential.Token);

                var req = JsonConvert.SerializeObject(request);
                var res = await _client.PostAsync("SinglePost",
                    new StringContent(req, Encoding.UTF8, "application/json"));
                var rawContent = await res.Content.ReadAsStringAsync();
                var response = JsonConvert.DeserializeObject<FcSinglePostRes>(rawContent);
                _logger.LogInformation("Single Post {TraceId} ({Narration}) response [Status={StatusCode}], [ResponseCode={ResponseCode}]",
                    traceId, details.Narration, (int)res.StatusCode, response?.ResponseHeader.ResponseCode);

                if (response is null)
                {
                    _logger.LogError("Failed to deserialize the FastChannel Single Post response");
                    return (res.StatusCode, FailedSinglePost($"FastChannel returned HTTP {(int)res.StatusCode}."));
                }

                _logger.LogInformation("Single Post processed");
                return (res.StatusCode, response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Single Post send error ({Narration})", details.Narration);
                return (HttpStatusCode.BadGateway, FailedSinglePost("FastChannel is unavailable."));
            }
        }
    
    private static string ComputeSha512Hex(string input)
    {
        var hash = SHA512.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static FcAuthRes FailedAuth(string message) =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = "99", ResponseMessage = message },
            Key = null,
            Token = null,
            ExpiryDate = null
        };

    private static FcSinglePostRes FailedSinglePost(string message, string code = "99") =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = code, ResponseMessage = message },
            TraceId = null,
            BatchId = null
        };
}