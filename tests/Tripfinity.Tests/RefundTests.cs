using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Interfaces;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;
using Tripfinity.Models.ViewModels;
using Tripfinity.Services;

namespace Tripfinity.Tests;

/// <summary>Real booking, trip and payment services over a wallet whose answers are scripted per call.</summary>
public class RefundTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly Wallet _wallet = new();
    private readonly BookingService _bookings;
    private readonly TripService _trips;
    private readonly IHeldRefundService _held;
    private User _rider = null!, _marshal = null!;
    private BusTrip _trip = null!;

    public RefundTests()
    {
        var payments = new PaymentService(_db.Context, _wallet,
            new MarshalService(_db.Context, _wallet, new PayoutAccountVerifier(new FakeCipService(), NullLogger<PayoutAccountVerifier>.Instance)),
            new AdminService(_db.Context, _wallet, new ConfigurationBuilder().Build()), NullLogger<PaymentService>.Instance);
        _held = payments;
        _bookings = new BookingService(_db.Context, new TicketService(_db.Context, NullLogger<TicketService>.Instance,
            TestDataProtection.CreatePayload(), TestDataProtection.Configuration()), payments, NullLogger<BookingService>.Instance);
        _trips = new TripService(_db.Context, _bookings, NullLogger<TripService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private async Task SeedAsync(double hoursAhead = 48)
    {
        _rider = await _db.AddUserAsync("rider@example.com", "CorrectHorse1", walletId: "rider");
        _marshal = await _db.AddUserAsync("marshal@example.com", "CorrectHorse1", "Marshal", walletId: "marshal");
        await _db.AddUserAsync("admin@example.com", "CorrectHorse1", "Admin", walletId: "admin");
        _trip = new BusTrip
        {
            From = "Lagos", Destination = "Ibadan", Price = 500m, TotalSeats = 5, AvailableSeats = 5, VehicleId = "V",
            MarshalId = _marshal.Id, DepartureTime = DateTime.Now.AddHours(hoursAhead), CreatedAt = DateTime.Now
        };
        _db.Context.BusTrips.Add(_trip);
        await _db.Context.SaveChangesAsync();
    }

    private async Task<int> BookAsync(double hoursAhead = 48)
    {
        await SeedAsync(hoursAhead);
        var result = await _bookings.BookAsync("bus", _trip.Id, 2, _rider.Id);
        Assert.True(result.Success, result.Message);
        return result.Booking!.Id;
    }

    private Task<Booking> LoadAsync(int id) => _db.Context.Bookings.AsNoTracking().SingleAsync(b => b.Id == id);
    private Task<int> SeatsAsync() => _db.Context.BusTrips.Select(t => t.AvailableSeats).SingleAsync();
    private Task<TicketStatus> TicketAsync() => _db.Context.Tickets.Select(t => t.Status).SingleAsync();
    private Task<List<Transaction>> RecordsAsync() => _db.Context.Transactions.AsNoTracking().OrderBy(t => t.TransactionId).ToListAsync();

    private void AssertWallets(decimal rider, decimal marshal, decimal admin) =>
        Assert.Equal((rider, marshal, admin), (_wallet.Moved("rider"), _wallet.Moved("marshal"), _wallet.Moved("admin")));

    [Fact]
    public async Task A_paid_booking_keeps_its_payment_reference()
    {
        var booking = await LoadAsync(await BookAsync());

        Assert.Equal("debit:rider:1", booking.PaymentTransactionId);
        Assert.Equal(32, booking.PaymentTraceId!.Length);
        AssertWallets(-1000m, 800m, 200m);
    }

    [Theory]
    [InlineData(48, false, -200, 0, 200)]
    [InlineData(1, false, -400, 250, 150)]
    [InlineData(48, true, 0, -50, 50)]
    public async Task Cancelling_moves_the_right_amounts_and_records_each_step(double hours, bool byMarshal, int rider, int marshal, int admin)
    {
        var id = await BookAsync(hours);

        var result = await _bookings.CancelBookingAsync(id, byMarshal ? null : _rider.Id, "x");

        Assert.True(result.Success && !result.RefundNeedsReview, result.Message);
        AssertWallets(rider, marshal, admin);
        Assert.All(await RecordsAsync(), r => Assert.Equal(CashOutService.Completed, r.Status));
        Assert.Equal(BookingStatus.Cancelled, (await LoadAsync(id)).Status);
        Assert.Equal((5, TicketStatus.Cancelled), (await SeatsAsync(), await TicketAsync()));
    }

    [Fact]
    public async Task A_refused_refund_leaves_the_booking_active_and_can_be_retried()
    {
        var id = await BookAsync();
        _wallet.Script("credit:rider", "51");

        Assert.False((await _bookings.CancelBookingAsync(id, _rider.Id, "x")).Success);
        Assert.Equal(BookingStatus.Confirmed, (await LoadAsync(id)).Status);
        Assert.Equal((3, TicketStatus.Issued), (await SeatsAsync(), await TicketAsync()));
        AssertWallets(-1000m, 800m, 200m);

        Assert.True((await _bookings.CancelBookingAsync(id, _rider.Id, "x")).Success);
        AssertWallets(-200m, 0m, 200m);
    }

    [Fact]
    public async Task An_unconfirmed_refund_is_held_and_cannot_be_repeated()
    {
        var id = await BookAsync();
        _wallet.Script("credit:rider", "99");

        var result = await _bookings.CancelBookingAsync(id, _rider.Id, "x");

        Assert.True(result.Success && result.RefundNeedsReview);
        Assert.Contains("not confirmed", result.Message);
        Assert.Equal(CashOutService.Review, (await RecordsAsync()).Single(r => r.Type == PaymentService.RefundType).Status);
        Assert.False((await _bookings.CancelBookingAsync(id, _rider.Id, "x")).Success);
        Assert.Equal(1, _wallet.Count("credit:rider"));
    }

    [Theory]
    [InlineData("51")]
    [InlineData("99")]
    [InlineData("throw")]
    public async Task A_marshal_who_cannot_repay_does_not_block_or_repeat_the_refund(string code)
    {
        var id = await BookAsync();
        _wallet.Script("debit:marshal", code);

        var result = await _bookings.CancelBookingAsync(id, _rider.Id, "x");

        Assert.True(result.Success && !result.RefundNeedsReview, result.Message);
        Assert.Equal(CashOutService.Review, (await RecordsAsync()).Single(r => r.Type == PaymentService.ReversalType).Status);
        Assert.False((await _bookings.CancelBookingAsync(id, _rider.Id, "x")).Success);
        Assert.Equal(-200m, _wallet.Moved("rider"));
    }

    [Fact]
    public async Task A_second_cancellation_during_the_first_does_not_refund_again()
    {
        var id = await BookAsync();
        BookingResult? second = null;
        _wallet.During = async () => second = await _bookings.CancelBookingAsync(id, _rider.Id, "x");

        Assert.True((await _bookings.CancelBookingAsync(id, _rider.Id, "x")).Success);
        Assert.False(second!.Success);
        Assert.Equal(1, _wallet.Count("credit:rider"));
    }

    [Fact]
    public async Task A_used_ticket_cannot_be_cancelled()
    {
        var id = await BookAsync();
        await _db.Context.Tickets.ExecuteUpdateAsync(set => set.SetProperty(t => t.Status, TicketStatus.Validated));

        Assert.False((await _bookings.CancelBookingAsync(id, _rider.Id, "x")).Success);
        Assert.Equal(BookingStatus.Confirmed, (await LoadAsync(id)).Status);
        Assert.Equal(TicketStatus.Validated, await TicketAsync());
        Assert.Equal(0, _wallet.Count("credit:rider"));
    }

    [Fact]
    public async Task Cancelling_a_trip_reports_refunds_it_could_not_confirm()
    {
        await BookAsync();
        await _bookings.BookAsync("bus", _trip.Id, 1, _rider.Id);
        _wallet.Script("credit:rider", "51");

        var result = await _trips.CancelTripAsync(TransportType.Bus, _trip.Id, _marshal.Id, "breakdown");

        Assert.True(result.Success);
        Assert.Contains("1 of 2 refunds could not be confirmed", result.Message);
        Assert.Equal(2, await _db.Context.Bookings.CountAsync(b => b.Status == BookingStatus.Cancelled));
        Assert.Equal(1, await _db.Context.Transactions.CountAsync(t => t.Type == PaymentService.RefundType && t.Status == CashOutService.Review));
    }

    [Theory]
    [InlineData("00", "back in your wallet", false)]
    [InlineData("99", "refund is not confirmed", true)]
    public async Task A_failed_split_is_refunded_and_reported_truthfully(string refundCode, string message, bool held)
    {
        await SeedAsync();
        _wallet.Script("credit:admin", "51");
        _wallet.Script("refund:rider", refundCode);

        var result = await _bookings.BookAsync("bus", _trip.Id, 2, _rider.Id);

        Assert.False(result.Success);
        Assert.Contains(message, result.Message);
        AssertWallets(held ? -1000m : 0m, 0m, 0m);
        Assert.Equal(5, await SeatsAsync());
        Assert.Equal((1, 0), (_wallet.Count("debit:marshal"), _wallet.Count("refund:marshal")));
        var record = (await RecordsAsync()).SingleOrDefault(r => r.Status == CashOutService.Review);
        Assert.Equal(held ? "debit:rider:1" : null, record?.ExternalReference);
    }

    [Fact]
    public async Task An_unconfirmed_payment_is_held_and_issues_no_ticket()
    {
        await SeedAsync();
        _wallet.Script("debit:rider", "99");

        Assert.False((await _bookings.BookAsync("bus", _trip.Id, 2, _rider.Id)).Success);
        Assert.Equal((PaymentService.PaymentType, CashOutService.Review), (await RecordsAsync()).Select(r => (r.Type, r.Status)).Single());
        Assert.Equal(0, await _db.Context.Tickets.CountAsync());
    }

    private async Task<int> HeldIdAsync(string type) => Assert.Single(await _held.GetHeldAsync(), t => t.Type == type).TransactionId;
    private Task<Transaction> RecordAsync(int id) => _db.Context.Transactions.AsNoTracking().SingleAsync(t => t.TransactionId == id);

    private async Task<int> HoldRefundAsync()
    {
        var booking = await BookAsync();
        _wallet.Script("credit:rider", "99");
        await _bookings.CancelBookingAsync(booking, _rider.Id, "x");
        return await HeldIdAsync(PaymentService.RefundType);
    }

    [Fact]
    public async Task Admin_can_send_a_refund_that_never_arrived_exactly_once()
    {
        var id = await HoldRefundAsync();
        ServiceResult? second = null;
        _wallet.During = async () => second = await _held.SendAsync(id, 8);

        Assert.True((await _held.SendAsync(id, 7)).Success);
        Assert.False(second!.Success);
        Assert.False((await _held.SendAsync(id, 7)).Success);
        AssertWallets(-200m, 0m, 200m);
        var record = await RecordAsync(id);
        Assert.Equal(CashOutService.Completed, record.Status);
        Assert.EndsWith(": sent by admin #7", record.Description);
        Assert.Empty(await _held.GetHeldAsync());
    }

    [Fact]
    public async Task Admin_can_confirm_a_refund_that_arrived_but_never_write_one_off()
    {
        var id = await HoldRefundAsync();

        Assert.False((await _held.CloseAsync(id, 7)).Success);
        Assert.Single(await _held.GetHeldAsync());
        Assert.True((await _held.ConfirmAsync(id, 7)).Success);
        Assert.Equal(1, _wallet.Count("credit:rider"));
        Assert.Equal(CashOutService.Completed, (await RecordAsync(id)).Status);
    }

    [Theory]
    [InlineData("51", "refused it: message")]
    [InlineData("99", "did not confirm")]
    [InlineData("throw", "not responding")]
    public async Task A_refund_that_fails_again_stays_on_the_list(string code, string message)
    {
        var id = await HoldRefundAsync();
        _wallet.Script("credit:rider", code);

        var result = await _held.SendAsync(id, 7);

        Assert.False(result.Success);
        Assert.Contains(message, result.Message);
        Assert.Contains("attempt by admin #7", Assert.Single(await _held.GetHeldAsync()).Description);
    }

    [Theory]
    [InlineData(true, 0, CashOutService.Completed)]
    [InlineData(false, 800, CashOutService.Failed)]
    public async Task Admin_can_take_back_or_write_off_a_marshals_share(bool send, int marshal, string status)
    {
        var booking = await BookAsync();
        _wallet.Script("debit:marshal", "51");
        await _bookings.CancelBookingAsync(booking, _rider.Id, "x");
        var id = await HeldIdAsync(PaymentService.ReversalType);

        Assert.True((send ? await _held.SendAsync(id, 7) : await _held.CloseAsync(id, 7)).Success);
        AssertWallets(-200m, marshal, 200m);
        Assert.Equal(status, (await RecordAsync(id)).Status);
    }

    [Theory]
    [InlineData("00", 0, 0)]
    [InlineData("99", -1000, 1)]
    public async Task A_failed_booking_is_refunded_by_reversing_its_own_payment(string code, int rider, int left)
    {
        await SeedAsync();
        _wallet.Script("credit:admin", "51");
        _wallet.Script("refund:rider", "99", code);
        await _bookings.BookAsync("bus", _trip.Id, 2, _rider.Id);
        var id = await HeldIdAsync(PaymentService.RefundType);

        Assert.Equal(left == 0, (await _held.SendAsync(id, 7)).Success);
        Assert.Equal(rider, _wallet.Moved("rider"));
        Assert.Equal((2, 0), (_wallet.Count("refund:rider"), _wallet.Count("credit:rider")));
        Assert.Equal(left, (await _held.GetHeldAsync()).Count);
        Assert.Equal("debit:rider:1", (await RecordAsync(id)).ExternalReference);
    }

    [Theory]
    [InlineData(true, 1000, CashOutService.Reversed)]
    [InlineData(false, 0, CashOutService.Failed)]
    public async Task An_unconfirmed_payment_can_be_refunded_or_closed_but_not_confirmed(bool charged, int credited, string status)
    {
        await SeedAsync();
        _wallet.Script("debit:rider", "99");
        await _bookings.BookAsync("bus", _trip.Id, 2, _rider.Id);
        var id = await HeldIdAsync(PaymentService.PaymentType);

        Assert.False((await _held.ConfirmAsync(id, 7)).Success);
        Assert.True((charged ? await _held.SendAsync(id, 7) : await _held.CloseAsync(id, 7)).Success);
        Assert.Equal(credited, _wallet.Moved("rider"));
        Assert.Equal(status, (await RecordAsync(id)).Status);
    }

    [Fact]
    public async Task Refunds_still_in_progress_are_not_listed_until_abandoned()
    {
        var id = await HoldRefundAsync();
        async Task AgeAsync(int minutes) => await _db.Context.Transactions.Where(t => t.TransactionId == id).ExecuteUpdateAsync(set => set
            .SetProperty(t => t.Status, CashOutService.Pending).SetProperty(t => t.CreatedAt, DateTime.Now.AddMinutes(-minutes)));

        await AgeAsync(5);
        Assert.Empty(await _held.GetHeldAsync());
        Assert.False((await _held.SendAsync(id, 7)).Success);
        await AgeAsync(11);
        Assert.Single(await _held.GetHeldAsync());
    }

    private sealed class Wallet : IWalletService
    {
        private readonly List<(string Key, string Wallet, decimal Amount, string Id)> _done = [];
        private readonly Dictionary<string, Queue<string>> _script = [];
        private readonly Dictionary<string, int> _calls = [];
        public Func<Task>? During { get; set; }

        public void Script(string key, params string[] codes) => _script[key] = new Queue<string>(codes);
        public decimal Moved(string wallet) => _done.Where(d => d.Wallet == wallet).Sum(d => d.Amount);
        public int Count(string key) => _calls.GetValueOrDefault(key);

        private async Task<(string Code, string Id)> NextAsync(string key)
        {
            _calls[key] = Count(key) + 1;
            if (key == "credit:rider" && During is { } work) { During = null; await work(); }
            var code = _script.TryGetValue(key, out var queue) && queue.Count > 0 ? queue.Dequeue() : "00";
            return code == "throw" ? throw new InvalidOperationException("no token") : (code, $"{key}:{Count(key)}");
        }

        private async Task<WalletTransaction> MoveAsync(string op, string wallet, decimal amount, decimal sign, string trace)
        {
            var (code, id) = await NextAsync($"{op}:{wallet}");
            if (code == "00") _done.Add((op, wallet, sign * amount, id));
            return new WalletTransaction
            {
                ResponseHeader = Header(code), Amount = amount, Balance = 0, Description = "", TransactionId = id, TraceId = trace
            };
        }

        public Task<WalletTransaction> CreditWalletAsync(CreditWalletRequest r) => MoveAsync("credit", r.CustomerId!, r.Amount, 1, r.TraceId!);
        public Task<WalletTransaction> DebitWalletAsync(DebitWalletRequest r) => MoveAsync("debit", r.CustomerId, r.Amount, -1, r.TraceId);

        public async Task<RefundResponse> RefundAsync(RefundRequest r)
        {
            var (code, id) = await NextAsync($"refund:{r.CustomerId}");
            if (code == "00") _done.Add(("refund", r.CustomerId, -_done.Single(d => d.Id == r.TransactionId).Amount, id));
            return new RefundResponse { ResponseHeader = Header(code) };
        }

        private static ResponseHeader Header(string code) => new() { ResponseCode = code, ResponseMessage = "message" };

        public Task<CreateWalletResponse> CreateWalletAsync(CreateWalletRequest r) => throw new NotSupportedException();
        public Task<GetBalanceResponse> GetBalanceAsync(GetBalanceRequest r) => throw new NotSupportedException();
        public Task<GetTransactionResponse> GetTransactionAsync(GetTransactionRequest r) => throw new NotSupportedException();
        public Task<WalletNameEnquiryResponse> WalletNameEnquiryAsync(WalletNameEnquiryRequest r) => throw new NotSupportedException();
        public Task<GetTransactionListResponse> GetTransactionList(GetTransactionListRequest r) => throw new NotSupportedException();
        public Task EnsureAuthenticatedAsync() => Task.CompletedTask;
        public Task<MarshalWalletViewModel> BuildWalletInfoAsync(string walletId, int page) => throw new NotSupportedException();
    }
}
