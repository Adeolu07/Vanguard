using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Tripfinity.Interfaces;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Tables;
using Tripfinity.Models.ViewModels;
using Tripfinity.Services;

namespace Tripfinity.Tests;

public class CashOutServiceTests
{
    private readonly List<string> _calls = [];

    private async Task<(TestDatabase Db, CashOutService Service, Wallet Wallet, Bank Bank, int MarshalId)> SetUpAsync()
    {
        var db = new TestDatabase();
        var marshal = await db.AddUserAsync("marshal@example.com", "CorrectHorse1", role: "Marshal");
        db.Context.MarshalBankAccounts.Add(new MarshalBankAccount
        {
            MarshalId = marshal.Id, AccountNumber = "0123456789", BankCode = "000014", BankName = "Access Bank",
            AccountName = "TEST USER", FirstName = "Test", LastName = "User", CreatedAt = DateTime.UtcNow
        });
        await db.Context.SaveChangesAsync();

        var wallet = new Wallet(_calls);
        var bank = new Bank(_calls);
        return (db, new CashOutService(db.Context, wallet, bank, NullLogger<CashOutService>.Instance), wallet, bank, marshal.Id);
    }

    private static Task<Transaction> RecordAsync(TestDatabase db) =>
        db.Context.Transactions.AsNoTracking().SingleAsync(t => t.Type == CashOutService.TransactionType);

    [Fact]
    public async Task Debits_the_wallet_before_paying_the_bank()
    {
        var (db, service, wallet, _, id) = await SetUpAsync();
        using var _db = db;

        var result = await service.CashOutAsync(id, 400m);

        Assert.True(result.Success, result.Message);
        Assert.Equal(["debit", "pay"], _calls);
        Assert.Equal(600m, wallet.Balance);
        var record = await RecordAsync(db);
        Assert.Equal((CashOutService.Completed, "debit-1"), (record.Status, record.ExternalReference));
    }

    [Theory]
    [InlineData("51", CashOutService.Failed)]
    [InlineData("99", CashOutService.Review)]
    public async Task Pays_nothing_when_the_debit_is_not_confirmed(string code, string status)
    {
        var (db, service, wallet, _, id) = await SetUpAsync();
        using var _db = db;
        wallet.DebitCode = code;

        Assert.False((await service.CashOutAsync(id, 400m)).Success);
        Assert.Equal(["debit"], _calls);
        Assert.Equal(status, (await RecordAsync(db)).Status);
    }

    [Theory]
    [InlineData(1000.01)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10.005)]
    public async Task Refuses_bad_amounts_without_moving_money(double amount)
    {
        var (db, service, _, _, id) = await SetUpAsync();
        using var _db = db;

        Assert.False((await service.CashOutAsync(id, (decimal)amount)).Success);
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "07")]
    [InlineData(HttpStatusCode.BadRequest, "06")]
    [InlineData(HttpStatusCode.BadGateway, IFastChannelService.NotSentCode)]
    public async Task Returns_the_money_when_the_payout_was_definitely_refused(HttpStatusCode http, string code)
    {
        var (db, service, wallet, bank, id) = await SetUpAsync();
        using var _db = db;
        (bank.Http, bank.Code) = (http, code);

        Assert.False((await service.CashOutAsync(id, 400m)).Success);
        Assert.Equal(["debit", "pay", "refund"], _calls);
        Assert.Equal(1000m, wallet.Balance);
        Assert.Equal(CashOutService.Reversed, (await RecordAsync(db)).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "99")]
    [InlineData(HttpStatusCode.OK, "09")]
    [InlineData(HttpStatusCode.InternalServerError, "06")]
    [InlineData(HttpStatusCode.OK, null)]
    public async Task Never_refunds_a_payout_that_may_have_gone_through(HttpStatusCode http, string? code)
    {
        var (db, service, wallet, bank, id) = await SetUpAsync();
        using var _db = db;
        (bank.Http, bank.Code) = (http, code);

        Assert.False((await service.CashOutAsync(id, 400m)).Success);
        Assert.Equal(["debit", "pay"], _calls);
        Assert.Equal(600m, wallet.Balance);
        Assert.Equal(CashOutService.Review, (await RecordAsync(db)).Status);
    }

    [Fact]
    public async Task A_failed_refund_is_held_for_review()
    {
        var (db, service, wallet, bank, id) = await SetUpAsync();
        using var _db = db;
        bank.Code = "07";
        wallet.RefundCode = "99";

        Assert.False((await service.CashOutAsync(id, 400m)).Success);
        Assert.Equal(CashOutService.Review, (await RecordAsync(db)).Status);
    }

    [Fact]
    public async Task A_second_request_during_a_payout_is_refused()
    {
        var (db, service, _, bank, id) = await SetUpAsync();
        using var _db = db;
        ServiceResult? second = null;
        bank.WhilePaying = async () => second = await service.CashOutAsync(id, 100m);

        Assert.True((await service.CashOutAsync(id, 400m)).Success);
        Assert.False(second!.Success);
        Assert.Equal(["debit", "pay"], _calls);
    }

    [Fact]
    public async Task Repeating_the_same_amount_straight_away_is_refused_but_a_different_one_is_not()
    {
        var (db, service, _, _, id) = await SetUpAsync();
        using var _db = db;

        Assert.True((await service.CashOutAsync(id, 400m)).Success);
        Assert.False((await service.CashOutAsync(id, 400m)).Success);
        Assert.True((await service.CashOutAsync(id, 100m)).Success);
        Assert.Equal(["debit", "pay", "debit", "pay"], _calls);
    }

    private async Task<(TestDatabase Db, CashOutService Service, Wallet Wallet, int Id)> HeldAsync(string? payoutCode = "99", string debitCode = "00")
    {
        var (db, service, wallet, bank, marshalId) = await SetUpAsync();
        bank.Code = payoutCode;
        wallet.DebitCode = debitCode;
        await service.CashOutAsync(marshalId, 400m);
        _calls.Clear();
        return (db, service, wallet, Assert.Single(await service.GetHeldAsync()).TransactionId);
    }

    [Fact]
    public async Task Admin_can_confirm_a_held_cash_out_as_paid_without_moving_money()
    {
        var (db, service, wallet, id) = await HeldAsync();
        using var _db = db;

        Assert.True((await service.ConfirmPaidAsync(id, 7)).Success);
        var record = await RecordAsync(db);
        Assert.Equal(CashOutService.Completed, record.Status);
        Assert.Contains("admin #7", record.Description);
        Assert.Empty(_calls);
        Assert.Equal(600m, wallet.Balance);
        Assert.Empty(await service.GetHeldAsync());
    }

    [Fact]
    public async Task Admin_refund_pays_back_once_even_when_two_admins_act_together()
    {
        var (db, service, wallet, id) = await HeldAsync();
        using var _db = db;
        ServiceResult? second = null;
        wallet.WhileRefunding = async () => second = await service.RefundAsync(id, 8);

        Assert.True((await service.RefundAsync(id, 7)).Success);
        Assert.False(second!.Success);
        Assert.False((await service.RefundAsync(id, 7)).Success);
        Assert.False((await service.ConfirmPaidAsync(id, 7)).Success);
        Assert.Equal(["refund"], _calls);
        Assert.Equal(1000m, wallet.Balance);
        Assert.Equal(CashOutService.Reversed, (await RecordAsync(db)).Status);
    }

    [Fact]
    public async Task An_unconfirmed_admin_refund_goes_back_on_the_list()
    {
        var (db, service, wallet, id) = await HeldAsync();
        using var _db = db;
        wallet.RefundCode = "99";

        Assert.False((await service.RefundAsync(id, 7)).Success);
        Assert.Contains("refund by admin #7 not confirmed", Assert.Single(await service.GetHeldAsync()).Description);
    }

    [Fact]
    public async Task An_unconfirmed_debit_can_only_be_closed()
    {
        var (db, service, _, id) = await HeldAsync(debitCode: "99");
        using var _db = db;

        Assert.False((await service.RefundAsync(id, 7)).Success);
        Assert.False((await service.ConfirmPaidAsync(id, 7)).Success);
        Assert.Single(await service.GetHeldAsync());
        Assert.True((await service.CloseAsync(id, 7)).Success);
        Assert.Empty(_calls);
        Assert.Equal(CashOutService.Failed, (await RecordAsync(db)).Status);
    }

    [Theory]
    [InlineData(CashOutService.Pending, 11, true)]
    [InlineData(CashOutService.Pending, 5, false)]
    [InlineData(CashOutService.Settling, 11, true)]
    [InlineData(CashOutService.Settling, 5, false)]
    [InlineData(CashOutService.Completed, 11, false)]
    public async Task Only_abandoned_or_held_cash_outs_can_be_settled(string status, int minutesOld, bool listed)
    {
        var (db, service, _, id) = await HeldAsync();
        using var _db = db;
        var when = DateTime.Now.AddMinutes(-minutesOld);
        await db.Context.Transactions.Where(t => t.TransactionId == id).ExecuteUpdateAsync(set => set
            .SetProperty(t => t.Status, status).SetProperty(t => t.CreatedAt, when).SetProperty(t => t.CompletedAt, when));

        Assert.Equal(listed ? 1 : 0, (await service.GetHeldAsync()).Count);
        Assert.Equal(listed, (await service.CloseAsync(id, 7)).Success);
    }

    private static ResponseHeader Header(string code) => new() { ResponseCode = code, ResponseMessage = "message" };

    private sealed class Bank(List<string> calls) : IFastChannelService
    {
        public HttpStatusCode Http { get; set; } = HttpStatusCode.OK;
        public string? Code { get; set; } = "00";
        public Func<Task>? WhilePaying { get; set; }

        public Task<(HttpStatusCode StatusCode, FcAuthRes? Response)> Authentication(FcAuthReq request) => throw new NotSupportedException();

        public async Task<(HttpStatusCode StatusCode, FcSinglePostRes? Response)> SinglePostAsync(TransactionDetails details)
        {
            calls.Add("pay");
            if (WhilePaying is { } work) { WhilePaying = null; await work(); }
            return (Http, Code is null ? null : new FcSinglePostRes { ResponseHeader = Header(Code) });
        }
    }

    private sealed class Wallet(List<string> calls) : IWalletService
    {
        public decimal Balance { get; private set; } = 1000m;
        public string DebitCode { get; set; } = "00";
        public string RefundCode { get; set; } = "00";
        public Func<Task>? WhileRefunding { get; set; }
        private decimal _lastDebit;

        public Task<GetBalanceResponse> GetBalanceAsync(GetBalanceRequest getBalance) =>
            Task.FromResult(new GetBalanceResponse { ResponseHeader = Header("00"), Balance = Balance });

        public Task<WalletTransaction> DebitWalletAsync(DebitWalletRequest debitWallet)
        {
            calls.Add("debit");
            if (DebitCode == "00") Balance -= _lastDebit = debitWallet.Amount;
            return Task.FromResult(new WalletTransaction
            {
                ResponseHeader = Header(DebitCode), Amount = debitWallet.Amount, Balance = Balance,
                Description = debitWallet.Description, TransactionId = "debit-1", TraceId = debitWallet.TraceId
            });
        }

        public async Task<RefundResponse> RefundAsync(RefundRequest refund)
        {
            calls.Add("refund");
            Assert.Equal("debit-1", refund.TransactionId);
            if (WhileRefunding is { } work) { WhileRefunding = null; await work(); }
            if (RefundCode == "00") Balance += _lastDebit;
            return new RefundResponse { ResponseHeader = Header(RefundCode) };
        }

        public Task<CreateWalletResponse> CreateWalletAsync(CreateWalletRequest createWallet) => throw new NotSupportedException();
        public Task<WalletTransaction> CreditWalletAsync(CreditWalletRequest creditWallet) => throw new NotSupportedException();
        public Task<GetTransactionResponse> GetTransactionAsync(GetTransactionRequest getTransaction) => throw new NotSupportedException();
        public Task<WalletNameEnquiryResponse> WalletNameEnquiryAsync(WalletNameEnquiryRequest request) => throw new NotSupportedException();
        public Task<GetTransactionListResponse> GetTransactionList(GetTransactionListRequest request) => throw new NotSupportedException();
        public Task EnsureAuthenticatedAsync() => Task.CompletedTask;
        public Task<MarshalWalletViewModel> BuildWalletInfoAsync(string walletId, int page) => throw new NotSupportedException();
    }
}
