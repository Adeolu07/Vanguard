using Microsoft.EntityFrameworkCore;
using Tripfinity.Interfaces;
using Tripfinity.Models.Data;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Tables;
using Tripfinity.Utilities;

namespace Tripfinity.Services;

/// <summary>
/// Moves money for bookings. Every refund step is recorded in Transactions before it is sent, and a step
/// the wallet service did not confirm stays there as Review: repeating it blindly could pay someone twice.
/// </summary>
public class PaymentService(
    AppDbContext db,
    IWalletService wallets,
    IMarshalService marshals,
    IAdminService admins,
    ILogger<PaymentService> logger) : IPaymentService, IHeldRefundService
{
    // Transaction.Type holds at most 12 characters.
    public const string RefundType = "TripRefund", ReversalType = "TripReversal", PaymentType = "TripPayment";
    private static readonly string[] HeldTypes = [RefundType, ReversalType, PaymentType];

    private enum Outcome { Done, Refused, Unknown }
    private sealed record Step(string Type, string? WalletId, decimal Amount, string Description);

    public async Task<PaymentResult> ProcessPaymentAsync(User user, Booking booking)
    {
        var traceId = NewTrace();
        var (paid, transactionId, message) = await SendAsync(() => wallets.DebitWalletAsync(new DebitWalletRequest
        {
            Amount = booking.TotalAmount,
            CustomerId = user.UserWalletId!,
            Description = $"Tripfinity {booking.TransportType} booking #{booking.Id}",
            TraceId = traceId
        }));

        if (paid == Outcome.Refused) return Fail(message ?? "Payment failed.");
        if (paid == Outcome.Unknown)
        {
            var reference = await HoldAsync(PaymentType, user.UserWalletId, booking.TotalAmount,
                $"Booking #{booking.Id} payment not confirmed, no ticket issued", null);
            return Fail($"Your wallet did not confirm the payment, so nothing was booked. Check your balance before trying again. Quote reference {reference} if money is missing.");
        }

        // Saved at once, so the payment can be traced even if the app stops before the booking is confirmed.
        booking.PaymentTransactionId = transactionId;
        booking.PaymentTraceId = traceId;
        await db.Bookings.Where(b => b.Id == booking.Id).ExecuteUpdateAsync(set => set
            .SetProperty(b => b.PaymentTransactionId, transactionId).SetProperty(b => b.PaymentTraceId, traceId));

        var marshalWallet = await marshals.GetMarshalWalletIdAsync(booking);
        var adminWallet = await admins.GetAdminWalletIdAsync();
        if (string.IsNullOrEmpty(marshalWallet) || string.IsNullOrEmpty(adminWallet))
            return await UndoPaymentAsync(user, booking, []);

        var marshalShare = decimal.Round(booking.TotalAmount * 0.8m, 2);
        var credited = new List<(string Wallet, decimal Amount, Outcome Outcome, string? Id)>();
        foreach (var (wallet, amount, label) in new[]
                 {
                     (marshalWallet, marshalShare, "Earnings"),
                     (adminWallet, booking.TotalAmount - marshalShare, "Commission")
                 })
        {
            var credit = await CreditAsync(wallet, amount, $"{label} from booking #{booking.Id}", NewTrace());
            credited.Add((wallet, amount, credit.Outcome, credit.Id));
            if (credit.Outcome != Outcome.Done) return await UndoPaymentAsync(user, booking, credited);
        }

        return new PaymentResult { Success = true, TransactionId = transactionId, TraceId = traceId };
    }

    public async Task<PaymentResult> ProcessCancellationAsync(Booking booking, User user, bool isMarshalCancelling, DateTime tripTime)
    {
        var now = DateTime.Now;
        if (!isMarshalCancelling && now >= tripTime)
            return new PaymentResult { Success = true, Refunded = false };

        // Marshal cancels: full refund, marshal also pays a 5% penalty. Passenger cancels more than 2 hours
        // ahead: 80%, the platform keeps its 20%. Later than that: 60%.
        var (refundRate, marshalRate, label) =
            isMarshalCancelling ? (1m, 0.85m, "Full refund – marshal cancelled")
            : tripTime > now.AddHours(2) ? (0.8m, 0.8m, "80% refund – user cancelled")
            : (0.6m, 0.55m, "60% refund – late cancellation");
        var refund = decimal.Round(booking.TotalAmount * refundRate, 2);
        var fromMarshal = decimal.Round(booking.TotalAmount * marshalRate, 2);

        List<Step> steps =
        [
            new(RefundType, user.UserWalletId, refund, $"{label} booking #{booking.Id}"),
            new(ReversalType, await marshals.GetMarshalWalletIdAsync(booking), fromMarshal,
                isMarshalCancelling ? $"Reversal + penalty – marshal cancelled booking #{booking.Id}" : $"Reversal – cancelled booking #{booking.Id}")
        ];
        if (refund != fromMarshal)
            steps.Add(new(ReversalType, await admins.GetAdminWalletIdAsync(), refund - fromMarshal, $"Commission reversal – cancelled booking #{booking.Id}"));

        List<(Step Step, Transaction Record)> plan = [];
        foreach (var step in steps)
        {
            if (await RecordAsync(step.Type, step.WalletId, step.Amount, step.Description, CashOutService.Pending) is { } record)
                plan.Add((step, record));
            else
                logger.LogError("Booking {BookingId}: no account for \"{Step}\" of {Amount}", booking.Id, step.Description, step.Amount);
        }

        if (plan.Count == 0 || plan[0].Step.Type != RefundType) return Fail("Your refund could not be made, so your booking is still active.");

        // The passenger comes first. What the marshal and platform owe back never holds up their refund.
        var (passengerStep, passengerRecord) = plan[0];
        var (paid, message) = await RunAsync(passengerStep, passengerRecord);

        // A passenger can simply try again. When the marshal cancels the trip is gone, so it must be settled by hand.
        if (paid == Outcome.Refused && !isMarshalCancelling)
        {
            foreach (var (_, record) in plan) await SetStatusAsync(record, CashOutService.Failed, null);
            return Fail($"Your refund could not be made, so your booking is still active. {message}".Trim());
        }
        if (paid != Outcome.Done) await ReviewAsync(passengerRecord, null);

        foreach (var (step, record) in plan.Skip(1))
            if ((await RunAsync(step, record)).Outcome != Outcome.Done)
                await ReviewAsync(record, null);

        return new PaymentResult
        {
            Success = true,
            Refunded = true,
            NeedsReview = paid != Outcome.Done,
            ErrorMessage = paid == Outcome.Done ? null
                : $"Your refund of ₦{refund:N2} is not confirmed yet. Quote reference {passengerRecord.TransactionId} if it does not arrive."
        };
    }

    public Task<List<Transaction>> GetHeldAsync() => db.ListHeldAsync(HeldTypes);

    public Task<ServiceResult> SendAsync(int id, int adminId) => SettleAsync(id, adminId, async held =>
    {
        var walletId = held.User?.UserWalletId;
        if (string.IsNullOrEmpty(walletId)) return null;

        // A failed booking keeps the ID of the passenger's payment, which can be reversed directly.
        if (held.Type == RefundType && !string.IsNullOrEmpty(held.ExternalReference))
        {
            if (!await ReverseAsync(walletId, held.ExternalReference, held.Description.Split(": ")[0]))
                return await StillHeldAsync(held, adminId, "The wallet service did not confirm the refund. Check the wallet before trying again.");
        }
        else
        {
            // The original trace ID goes along, so the partner can recognise a repeat.
            var toWallet = held.Type != ReversalType;
            var step = new Step(toWallet ? RefundType : ReversalType, walletId, held.Amount, held.Description.Split(": ")[0]);
            var (outcome, message) = await RunAsync(step, held);
            if (outcome != Outcome.Done)
                return await StillHeldAsync(held, adminId, outcome == Outcome.Refused
                    ? $"The wallet service refused it: {message ?? "no reason given"}"
                    : "The wallet service did not confirm it. Check the wallet before trying again.");
        }

        var status = held.Type == PaymentType ? CashOutService.Reversed : CashOutService.Completed;
        await NoteAsync(held, status, $"sent by admin #{adminId}");
        return ServiceResult.Ok(held.Type == ReversalType
            ? $"Reference {id}: ₦{held.Amount:N2} taken back."
            : $"Reference {id}: ₦{held.Amount:N2} refunded.");
    });

    public Task<ServiceResult> ConfirmAsync(int id, int adminId) => SettleAsync(id, adminId, async held =>
    {
        // An unconfirmed payment has no booking behind it, so it can never count as completed.
        if (held.Type == PaymentType) return null;
        await NoteAsync(held, CashOutService.Completed, $"confirmed by admin #{adminId}");
        return ServiceResult.Ok($"Reference {id} marked as done. No money was moved.");
    });

    public Task<ServiceResult> CloseAsync(int id, int adminId) => SettleAsync(id, adminId, async held =>
    {
        // A passenger's refund is either paid or still owed.
        if (held.Type == RefundType) return null;
        await NoteAsync(held, CashOutService.Failed, $"closed by admin #{adminId}");
        return ServiceResult.Ok($"Reference {id} closed. No money was moved.");
    });

    /// <summary><paramref name="act"/> returns null when it does not apply to this kind of transaction.</summary>
    private async Task<ServiceResult> SettleAsync(int id, int adminId, Func<Transaction, Task<ServiceResult?>> act)
    {
        if (await db.ClaimHeldAsync(id, HeldTypes) is not { } held)
            return ServiceResult.Fail($"Reference {id} is not waiting for review. Someone may have settled it already.");

        var result = await act(held);
        if (result is null)
        {
            await SetStatusAsync(held, CashOutService.Review, held.ExternalReference);
            return ServiceResult.Fail($"That is not possible for reference {id}.");
        }

        logger.LogInformation("Admin {AdminId} settled transaction {TransactionId}: {Outcome}", adminId, id, result.Message);
        return result;
    }

    private async Task<ServiceResult> StillHeldAsync(Transaction held, int adminId, string message)
    {
        await NoteAsync(held, CashOutService.Review, $"attempt by admin #{adminId} did not go through");
        return ServiceResult.Fail($"Reference {held.TransactionId} is still open. {message}");
    }

    private Task NoteAsync(Transaction held, string status, string note)
    {
        DateTime? finished = status == CashOutService.Review ? null : DateTime.Now;
        var description = held.WithNote(note);
        return db.Transactions.Where(t => t.TransactionId == held.TransactionId).ExecuteUpdateAsync(set => set
            .SetProperty(t => t.Status, status).SetProperty(t => t.CompletedAt, finished).SetProperty(t => t.Description, description));
    }

    /// <summary>The split failed after the passenger paid: give everything back, and say so only if it is true.</summary>
    private async Task<PaymentResult> UndoPaymentAsync(User user, Booking booking,
        List<(string Wallet, decimal Amount, Outcome Outcome, string? Id)> credited)
    {
        foreach (var credit in credited.Where(c => c.Outcome != Outcome.Refused))
        {
            // A plain debit, as in a cancellation: the partner's reversal call is meant for debits, not credits.
            var step = new Step(ReversalType, credit.Wallet, credit.Amount, $"Reversal – booking #{booking.Id} failed");
            if (await RecordAsync(step.Type, step.WalletId, step.Amount, step.Description, CashOutService.Pending) is not { } record) continue;
            if (credit.Outcome == Outcome.Unknown || (await RunAsync(step, record)).Outcome != Outcome.Done)
                await ReviewAsync(record, credit.Id);
        }

        if (await ReverseAsync(user.UserWalletId!, booking.PaymentTransactionId, $"Booking #{booking.Id} failed – refunding"))
            return Fail("The booking could not be completed. Your money is back in your wallet.");

        var reference = await HoldAsync(RefundType, user.UserWalletId, booking.TotalAmount,
            $"Booking #{booking.Id} failed, refund not confirmed", booking.PaymentTransactionId);
        return Fail($"The booking could not be completed and your refund is not confirmed yet. Quote reference {reference} if it does not arrive.");
    }

    private async Task<bool> ReverseAsync(string walletId, string? transactionId, string description)
    {
        if (string.IsNullOrEmpty(transactionId)) return false;
        try
        {
            var response = await wallets.RefundAsync(new RefundRequest
            {
                CustomerId = walletId, TransactionId = transactionId, Description = description
            });
            return Read(response?.ResponseHeader) == Outcome.Done;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not reverse wallet transaction {TransactionId}", transactionId);
            return false;
        }
    }

    private async Task<(Outcome Outcome, string? Message)> RunAsync(Step step, Transaction record)
    {
        var (outcome, id, message) = step.Type == RefundType
            ? await CreditAsync(step.WalletId!, step.Amount, step.Description, record.InternalReference!)
            : await SendAsync(() => wallets.DebitWalletAsync(new DebitWalletRequest
            {
                Amount = step.Amount, CustomerId = step.WalletId!, Description = step.Description, TraceId = record.InternalReference!
            }));
        if (outcome == Outcome.Done) await SetStatusAsync(record, CashOutService.Completed, id);
        return (outcome, message);
    }

    private Task<(Outcome Outcome, string? Id, string? Message)> CreditAsync(string walletId, decimal amount, string description, string traceId) =>
        SendAsync(() => wallets.CreditWalletAsync(new CreditWalletRequest
        {
            Amount = amount, CustomerId = walletId, Description = description, TraceId = traceId
        }));

    private async Task<(Outcome Outcome, string? Id, string? Message)> SendAsync(Func<Task<WalletTransaction>> send)
    {
        try
        {
            var reply = await send();
            return (Read(reply?.ResponseHeader), reply?.TransactionId, reply?.ResponseHeader?.ResponseMessage);
        }
        catch (Exception ex)
        {
            // The wallet client only throws while signing in, before any money request is sent.
            logger.LogError(ex, "Wallet service unreachable");
            return (Outcome.Refused, null, "The wallet service is not responding. Try again in a few minutes.");
        }
    }

    // 99 is the client's own "something went wrong", which includes timeouts after the request was sent.
    private static Outcome Read(ResponseHeader? header) => header?.ResponseCode switch
    {
        "00" => Outcome.Done,
        null or "" or "99" => Outcome.Unknown,
        _ => Outcome.Refused
    };

    private async Task<Transaction?> RecordAsync(string type, string? walletId, decimal amount, string description, string status)
    {
        var owner = string.IsNullOrEmpty(walletId) ? null
            : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserWalletId == walletId);
        if (owner is null) return null;

        var record = new Transaction
        {
            UserId = owner.Id, Type = type, Amount = amount, Description = description,
            InternalReference = NewTrace(), Status = status, CreatedAt = DateTime.Now
        };
        db.Transactions.Add(record);
        await db.SaveChangesAsync();
        return record;
    }

    private async Task<int?> HoldAsync(string type, string? walletId, decimal amount, string description, string? externalId)
    {
        var record = await RecordAsync(type, walletId, amount, description, CashOutService.Pending);
        if (record is not null) await ReviewAsync(record, externalId);
        return record?.TransactionId;
    }

    private Task ReviewAsync(Transaction record, string? externalId)
    {
        logger.LogError("Transaction {TransactionId} for user {UserId} needs manual review: {Description}",
            record.TransactionId, record.UserId, record.Description);
        return SetStatusAsync(record, CashOutService.Review, externalId);
    }

    private Task SetStatusAsync(Transaction record, string status, string? externalId)
    {
        DateTime? finished = status == CashOutService.Review ? null : DateTime.Now;
        return db.Transactions.Where(t => t.TransactionId == record.TransactionId).ExecuteUpdateAsync(set => set
            .SetProperty(t => t.Status, status).SetProperty(t => t.CompletedAt, finished).SetProperty(t => t.ExternalReference, externalId));
    }

    private static string NewTrace() => Guid.NewGuid().ToString("N");
    private static PaymentResult Fail(string message) => new() { Success = false, ErrorMessage = message };
}
