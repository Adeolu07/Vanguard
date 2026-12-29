using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Tripfinity.Interfaces;
using Tripfinity.Models;
using Tripfinity.Models.Data;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Tables;
using Tripfinity.Models.ViewModels;
using Tripfinity.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Tripfinity.Services;

public class WalletService : IWalletService
{
    private readonly HttpClient _client;
    private readonly ILogger<WalletService> _logger;
    private readonly IConfiguration _config;
    private readonly ExternalTokenStore _tokenStore;
    private readonly AppDbContext _context;

    // WalletStation (like FastChannel) reports an invalidated/obsolete token
    // with response code "01".
    private const string ObsoleteTokenCode = "01";

    public WalletService(HttpClient client,
        ILogger<WalletService> logger, IConfiguration config,
        AppDbContext context, ExternalTokenStore tokenStore)
    {
        _logger = logger;
        _client = client;
        _config = config;
        _tokenStore = tokenStore;
        _context = context;
    }

    public async Task EnsureAuthenticatedAsync() =>
        await SetAuthenticationAsync(forceRefresh: false);

    /// <summary>
    /// Discards the cached token and authenticates again, persisting the fresh
    /// token in the external token store table.
    /// </summary>
    private async Task RefreshAuthenticationAsync()
    {
        _logger.LogWarning("WalletStation reported an obsolete token; acquiring a fresh token.");
        await SetAuthenticationAsync(forceRefresh: true);
    }

    private async Task SetAuthenticationAsync(bool forceRefresh)
    {
        var token = await _tokenStore.GetTokenAsync(
            ExternalTokenStore.Providers.WalletStation,
            AcquireTokenAsync,
            forceRefresh);

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>
    /// Runs a WalletStation call once. When the provider answers with the
    /// obsolete-token code ("01"), a fresh token is acquired through the auth
    /// endpoint and the call is retried once.
    /// </summary>
    private async Task<T> ExecuteWithObsoleteTokenRetryAsync<T>(
        string operation,
        Func<Task<T>> execute,
        Func<T, ResponseHeader?> getHeader)
    {
        var result = await execute();

        if (getHeader(result)?.ResponseCode != ObsoleteTokenCode)
            return result;

        _logger.LogWarning(
            "WalletStation {Operation} returned an obsolete token; retrying once with a fresh token.",
            operation);

        try
        {
            await RefreshAuthenticationAsync();
            result = await execute();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "WalletStation token refresh after obsolete-token response failed for {Operation}", operation);
        }

        return result;
    }
    
    private async Task<(string Token, DateTime ExpiryDate)> AcquireTokenAsync()
    {
        var authRequest = new AuthenticationRequest
        {
            Username = _config["WalletStation:Username"]!,
            Password = _config["WalletStation:Password"]!,
        };

        var requestBody = JsonConvert.SerializeObject(authRequest);
        _logger.LogInformation("Requesting WalletStation service token");

        var response = await _client.PostAsync("Auth",
            new StringContent(requestBody, Encoding.UTF8, "application/json"));

        var rawContent = await response.Content.ReadAsStringAsync();
        _logger.LogInformation("Wallet Auth response [Status={StatusCode}]",
            (int)response.StatusCode);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Wallet auth failed [Status={StatusCode}]", (int)response.StatusCode);
            throw new InvalidOperationException("Unable to authenticate to wallet service.");
        }

        var result = JsonConvert.DeserializeObject<AuthenticationResponse>(rawContent);

        _logger.LogInformation("Wallet Auth result {Code}: {Message}",
            result?.ResponseHeader?.ResponseCode ?? "-",
            result?.ResponseHeader?.ResponseMessage ?? "-");

        if (result?.ResponseHeader?.ResponseCode != "00" || string.IsNullOrWhiteSpace(result.Token))
        {
            _logger.LogError("Wallet auth was not successful: {Code} {Message}",
                result?.ResponseHeader?.ResponseCode, result?.ResponseHeader?.ResponseMessage);
            throw new InvalidOperationException("Unable to authenticate to wallet service.");
        }

        if (!DateTime.TryParse(result.ExpiryDate, out var expiryDate))
            expiryDate = DateTime.Now.AddMinutes(30);

        _logger.LogInformation("Wallet token acquired, valid until {Expiry}", expiryDate);

        return (result.Token, expiryDate);
    }

    /// <summary>Transactions is null when the wallet service could not answer.</summary>
    public async Task<MarshalWalletViewModel> BuildWalletInfoAsync(string walletId, int page)
    {
        var model = new MarshalWalletViewModel
        {
            WalletId = walletId, Transactions = null, CurrentPage = page, TotalPages = 1
        };

        try
        {
            var balance = await GetBalanceAsync(new GetBalanceRequest { CustomerId = walletId });
            if (balance.ResponseHeader?.ResponseCode != "00") return model;

            var list = await GetTransactionList(new GetTransactionListRequest
            {
                CustomerId = walletId,
                SearchDetails = new SearchDetails
                {
                    Page = page,
                    ItemsPerPage = 10,
                    DateRange = new DateRange { Start = DateTime.Now.AddMonths(-3), End = DateTime.Now }
                }
            });

            model.Balance = balance.Balance;
            model.Transactions = list.TransactionDetailsList ?? [];
            model.TotalPages = list.Pagination?.TotalPages ?? 1;
            model.HasNext = list.Pagination?.HasNext ?? false;
            model.HasPrevious = list.Pagination?.HasPrevious ?? false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Wallet information unavailable for {WalletId}", walletId);
        }

        return model;
    }

    private async Task LogTransaction(WalletTransaction data, string type, string customerId)
    {
        if (data.ResponseHeader.ResponseCode != "00") return;

        var user = _context.Users.FirstOrDefault(u => u.UserWalletId == customerId);
        if (user == null)
        {
            _logger.LogWarning("Wallet transaction logged without user mapping for CustomerId {CustomerId}",
                customerId);
            return;
        }

        await SaveLogAsync(new Transaction
        {
            UserId = user.Id,
            Type = type,
            Amount = data.Amount,
            Currency = "NGN",
            Description = data.Description ?? "",
            ExternalReference = data.TransactionId,
            InternalReference = data.TraceId,
            Status = "Completed",
            CreatedAt = DateTime.Now,
            CompletedAt = DateTime.Now
        });
    }

    // The money has already moved. A failed log entry must not be reported as a failed payment,
    // nor linger in the context and break the caller's next save.
    private async Task SaveLogAsync(Transaction entry)
    {
        _context.Transactions.Add(entry);
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _context.Entry(entry).State = Microsoft.EntityFrameworkCore.EntityState.Detached;
            _logger.LogError(ex, "Could not log wallet transaction {TransactionId} for user {UserId}",
                entry.ExternalReference, entry.UserId);
        }
    }

    public async Task<CreateWalletResponse> CreateWalletAsync(CreateWalletRequest createWallet)
    {
        await EnsureAuthenticatedAsync();
        _logger.LogInformation("Creating Wallet...");

        return await ExecuteWithObsoleteTokenRetryAsync(
            "CreateAccount",
            () => CreateWalletCoreAsync(createWallet),
            result => result.ResponseHeader);
    }

    private async Task<CreateWalletResponse> CreateWalletCoreAsync(CreateWalletRequest createWallet)
    {
        try
        {
            var requestBody = JsonConvert.SerializeObject(createWallet);

            var response = await _client.PostAsync("CreateAccount",
                new StringContent(requestBody, Encoding.UTF8, "application/json"));

            var rawContent = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("Wallet CreateAccount response [Status={StatusCode}]", (int)response.StatusCode);

            var result = JsonConvert.DeserializeObject<CreateWalletResponse>(rawContent);

            // A 200 does not mean success: WalletStation reports business
            // failures in the body, and accountDetails is absent in that case.
            if (!response.IsSuccessStatusCode
                || result?.ResponseHeader is null
                || result.ResponseHeader.ResponseCode != "00"
                || string.IsNullOrEmpty(result.AccountDetails?.CustomerId))
            {
                _logger.LogWarning("Wallet creation not successful [Status={StatusCode}] {Code}: {Message}",
                    (int)response.StatusCode,
                    result?.ResponseHeader?.ResponseCode ?? "-",
                    result?.ResponseHeader?.ResponseMessage ?? "unreadable response");

                return result ?? FailedCreateWallet("Unexpected response from the wallet service.");
            }

            _logger.LogInformation("Wallet created successfully: {CustomerId}", result.AccountDetails.CustomerId);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreateWallet failed");
            return FailedCreateWallet(ex.Message);
        }
    }

    public async Task<WalletTransaction> CreditWalletAsync(CreditWalletRequest creditWallet)
    {
        await EnsureAuthenticatedAsync();
        _logger.LogInformation("Crediting Wallet...");

        return await ExecuteWithObsoleteTokenRetryAsync(
            "Credit",
            () => CreditWalletCoreAsync(creditWallet),
            result => result.ResponseHeader);
    }

    private async Task<WalletTransaction> CreditWalletCoreAsync(CreditWalletRequest creditWallet)
    {
        try
        {
            var requestBody = JsonConvert.SerializeObject(creditWallet);

            var response = await _client.PostAsync("Credit",
                new StringContent(requestBody, Encoding.UTF8, "application/json"));

            var rawContent = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("Wallet Credit response [Status={StatusCode}]", (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var errorJson = JsonConvert.DeserializeObject<WalletTransaction>(rawContent);
                _logger.LogWarning("Wallet credit error: {@Error}", errorJson);
                return errorJson!;
            }

            var result = JsonConvert.DeserializeObject<WalletTransaction>(rawContent);

            if (result!.ResponseHeader.ResponseCode == "00")
                _logger.LogInformation("Successfully credited wallet. New balance: {Balance}", result.Balance);

            await LogTransaction(result, "Credit", creditWallet.CustomerId!);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreditWallet failed");
            return FailedTransaction(ex.Message);
        }
    }

    public async Task<WalletTransaction> DebitWalletAsync(DebitWalletRequest debitWallet)
    {
        await EnsureAuthenticatedAsync();
        _logger.LogInformation("Debit Wallet...");

        return await ExecuteWithObsoleteTokenRetryAsync(
            "Debit",
            () => DebitWalletCoreAsync(debitWallet),
            result => result.ResponseHeader);
    }

    private async Task<WalletTransaction> DebitWalletCoreAsync(DebitWalletRequest debitWallet)
    {
        try
        {
            var requestBody = JsonConvert.SerializeObject(debitWallet);

            var response = await _client.PostAsync("Debit",
                new StringContent(requestBody, Encoding.UTF8, "application/json"));

            var rawContent = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("Wallet Debit response [Status={StatusCode}]", (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var errorJson = JsonConvert.DeserializeObject<WalletTransaction>(rawContent);
                _logger.LogWarning("Wallet debit error: {@Error}", errorJson);
                return errorJson!;
            }

            var result = JsonConvert.DeserializeObject<WalletTransaction>(rawContent);

            if (result!.ResponseHeader.ResponseCode == "00")
                _logger.LogInformation("Successfully debited wallet");

            await LogTransaction(result, "Debit", debitWallet.CustomerId);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DebitWallet failed");
            return FailedTransaction(ex.Message);
        }
    }

    public async Task<GetBalanceResponse> GetBalanceAsync(GetBalanceRequest getBalance)
    {
        await EnsureAuthenticatedAsync();
        _logger.LogInformation("Get Balance...");

        return await ExecuteWithObsoleteTokenRetryAsync(
            "GetBalance",
            () => GetBalanceCoreAsync(getBalance),
            result => result.ResponseHeader);
    }

    private async Task<GetBalanceResponse> GetBalanceCoreAsync(GetBalanceRequest getBalance)
    {
        try
        {
            var requestBody = JsonConvert.SerializeObject(getBalance);

            var response = await _client.PostAsync("GetBalance",
                new StringContent(requestBody, Encoding.UTF8, "application/json"));

            var rawContent = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("Wallet GetBalance response [Status={StatusCode}]", (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var errorJson = JsonConvert.DeserializeObject<GetBalanceResponse>(rawContent);
                _logger.LogError("Error in Fetching Balance: {@Error}", errorJson);
                return errorJson!;
            }

            var result = JsonConvert.DeserializeObject<GetBalanceResponse>(rawContent);

            if (result!.ResponseHeader.ResponseCode == "00")
                _logger.LogInformation("Successfully fetched balance: {Balance}", result.Balance);

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetBalance failed");
            return FailedGetBalance(ex.Message);
        }
    }

    public async Task<GetTransactionResponse> GetTransactionAsync(GetTransactionRequest getTransaction)
    {
        await EnsureAuthenticatedAsync();
        _logger.LogInformation("Get Transaction...");

        return await ExecuteWithObsoleteTokenRetryAsync(
            "GetTransaction",
            () => GetTransactionCoreAsync(getTransaction),
            result => result.ResponseHeader);
    }

    private async Task<GetTransactionResponse> GetTransactionCoreAsync(GetTransactionRequest getTransaction)
    {
        try
        {
            var requestBody = JsonConvert.SerializeObject(getTransaction);

            var response = await _client.PostAsync("GetTransaction",
                new StringContent(requestBody, Encoding.UTF8, "application/json"));

            var rawContent = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("Wallet GetTransaction response [Status={StatusCode}]", (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var errorJson = JsonConvert.DeserializeObject<GetTransactionResponse>(rawContent);
                _logger.LogWarning("Error in Fetching Transaction: {@Error}", errorJson);
                return errorJson!;
            }

            var result = JsonConvert.DeserializeObject<GetTransactionResponse>(rawContent);

            if (result!.ResponseHeader.ResponseCode == "00")
                _logger.LogInformation("Successfully fetched transaction {TransactionId}",
                    result.TransactionDetails!.TransactionId);

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetTransaction failed for {TransactionId}", getTransaction.TransactionId);
            return FailedGetTransaction(ex.Message);
        }
    }

    public async Task<RefundResponse> RefundAsync(RefundRequest refund)
    {
        await EnsureAuthenticatedAsync();
        _logger.LogInformation("Refund initiated");

        return await ExecuteWithObsoleteTokenRetryAsync(
            "DebitReversal",
            () => RefundCoreAsync(refund),
            result => result.ResponseHeader);
    }

    private async Task<RefundResponse> RefundCoreAsync(RefundRequest refund)
    {
        try
        {
            var requestBody = JsonConvert.SerializeObject(refund);

            var response = await _client.PostAsync("DebitReversal",
                new StringContent(requestBody, Encoding.UTF8, "application/json"));

            var rawContent = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("Wallet DebitReversal response [Status={StatusCode}]", (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var errorJson = JsonConvert.DeserializeObject<RefundResponse>(rawContent);
                _logger.LogWarning("Error in Refund: {@Error}", errorJson);
                return errorJson!;
            }

            var result = JsonConvert.DeserializeObject<RefundResponse>(rawContent);

            if (result!.ResponseHeader.ResponseCode == "00")
            {
                _logger.LogInformation("Successful refund");

                var original = _context.Transactions
                    .FirstOrDefault(t => t.ExternalReference == refund.TransactionId && t.Type == "Debit");

                if (original is null)
                    _logger.LogWarning("Refunded {TransactionId}, which has no local record", refund.TransactionId);
                else
                    await SaveLogAsync(new Transaction
                    {
                        UserId = original.UserId,
                        Type = "Refund",
                        Amount = original.Amount,
                        Currency = "NGN",
                        Description = $"Refund: {original.Description}",
                        ExternalReference = refund.TransactionId,
                        InternalReference = original.InternalReference ?? refund.TransactionId,
                        Status = "Completed",
                        CreatedAt = DateTime.Now,
                        CompletedAt = DateTime.Now
                    });
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Refund failed for {TransactionId}", refund.TransactionId);
            return FailedRefund(ex.Message);
        }
    }

    public async Task<GetTransactionListResponse> GetTransactionList(GetTransactionListRequest request)
    {
        await EnsureAuthenticatedAsync();
        _logger.LogInformation("Get Transaction List");

        return await ExecuteWithObsoleteTokenRetryAsync(
            "GetTransactionList",
            () => GetTransactionListCoreAsync(request),
            result => result.ResponseHeader);
    }

    private async Task<GetTransactionListResponse> GetTransactionListCoreAsync(GetTransactionListRequest request)
    {
        try
        {
            var requestBody = JsonConvert.SerializeObject(request);

            var response = await _client.PostAsync("GetTransactionList",
                new StringContent(requestBody, Encoding.UTF8, "application/json"));

            var rawContent = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("Wallet GetTransactionList response [Status={StatusCode}]", (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var errorJson = JsonConvert.DeserializeObject<GetTransactionListResponse>(rawContent);
                _logger.LogWarning("Error getting transaction list: {@Error}", errorJson);
                return errorJson!;
            }

            var jsonResponse = JsonConvert.DeserializeObject<GetTransactionListResponse>(rawContent);

            if (jsonResponse?.ResponseHeader.ResponseCode == "00")
                _logger.LogInformation("Successful Get Transaction List");
            else
                _logger.LogInformation("Unsuccessful Get Transaction List");

            return jsonResponse!;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetTransactionList failed for Customer {CustomerId}", request.CustomerId);
            return FailedGetTransactionList(ex.Message);
        }
    }

    public async Task<WalletNameEnquiryResponse> WalletNameEnquiryAsync(WalletNameEnquiryRequest request)
    {
        await EnsureAuthenticatedAsync();
        _logger.LogInformation("Name Enquiry...");

        return await ExecuteWithObsoleteTokenRetryAsync(
            "NameEnquiry",
            () => WalletNameEnquiryCoreAsync(request),
            result => result.ResponseHeader);
    }

    private async Task<WalletNameEnquiryResponse> WalletNameEnquiryCoreAsync(WalletNameEnquiryRequest request)
    {
        try
        {
            var requestBody = JsonConvert.SerializeObject(request);

            var response = await _client.PostAsync("NameEnquiry",
                new StringContent(requestBody, Encoding.UTF8, "application/json"));

            
            
            var rawContent = await response.Content.ReadAsStringAsync();
            var json = JObject.Parse(rawContent);
            var header = json["responseHeader"]?.ToObject<ResponseHeader>();

            if (header == null)
            {
                _logger.LogWarning("Name Enquiry returned no response header.");
                return FailedNameEnquiry("Unable to load account details.");
            }

            if (header.ResponseCode != "00")
            {
                _logger.LogWarning("Name Enquiry unsuccessful: {ResponseCode} {ResponseMessage}",
                    header.ResponseCode, header.ResponseMessage);

                // Preserve the obsolete-token code so the caller can refresh
                // the token and retry.
                return header.ResponseCode == ObsoleteTokenCode
                    ? FailedNameEnquiry(header)
                    : FailedNameEnquiry(header.ResponseMessage ?? "Unable to load account details.");
            }

            var accountDetails = json["accountDetails"] as JObject;
            var virtualAccount = (accountDetails?["virtualAccounts"] as JArray)?.FirstOrDefault() as JObject;

            if (virtualAccount == null)
            {
                _logger.LogWarning("Name Enquiry returned no virtual account.");
                return FailedNameEnquiry("No virtual account found.");
            }

            var result = new WalletNameEnquiryResponse
            {
                ResponseHeader = header,
                CustomerId = accountDetails?["customerId"]?.ToString() ?? "",
                CustomerAlias = accountDetails?["customerAlias"]?.ToString() ?? "",
                Bvn = accountDetails?["bvn"]?.ToString() ?? "",
                AccountNumber = virtualAccount["accountNumber"]?.ToString() ?? "",
                BankName = virtualAccount["bankName"]?.ToString() ?? "",
                BankCode = virtualAccount["bankCode"]?.ToString() ?? "",
                FirstName = virtualAccount["firstName"]?.ToString() ?? "",
                LastName = virtualAccount["lastName"]?.ToString() ?? "",
            };

            _logger.LogInformation("Successful name enquiry");

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Name enquiry failed for Customer {CustomerId}", request.CustomerId);
            return FailedNameEnquiry(ex.Message);
        }
    }

    private static WalletNameEnquiryResponse FailedNameEnquiry(string message) =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = "99", ResponseMessage = message },
            AccountNumber = null,
            FirstName = null,
            LastName = null,
            CustomerId = null,
            CustomerAlias = null,
            BankCode = null,
            BankName = null,
            Bvn = null,
        };

    private static WalletNameEnquiryResponse FailedNameEnquiry(ResponseHeader header) =>
        new()
        {
            ResponseHeader = header,
            AccountNumber = null,
            FirstName = null,
            LastName = null,
            CustomerId = null,
            CustomerAlias = null,
            BankCode = null,
            BankName = null,
            Bvn = null,
        };

    private static GetTransactionListResponse FailedGetTransactionList(string message) =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = "99", ResponseMessage = message },
            Pagination = null,
            TransactionDetailsList = null
        };

    private static WalletTransaction FailedTransaction(string message) =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = "99", ResponseMessage = message },
            Amount = 0,
            Balance = 0,
            Description = message,
            TransactionId = "",
            TraceId = ""
        };

    private static GetBalanceResponse FailedGetBalance(string message) =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = "99", ResponseMessage = message },
            Balance = 0
        };

    private static GetTransactionResponse FailedGetTransaction(string message) =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = "99", ResponseMessage = message },
            TransactionDetails = null
        };

    private static RefundResponse FailedRefund(string message) =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = "99", ResponseMessage = message },
            Amount = null
        };

    private static CreateWalletResponse FailedCreateWallet(string message) =>
        new()
        {
            ResponseHeader = new ResponseHeader { ResponseCode = "99", ResponseMessage = message },
            AccountDetails = null!
        };
}