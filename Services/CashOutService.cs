using System.Data;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Tripfinity.Interfaces;
using Tripfinity.Models.Data;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Tables;

namespace Tripfinity.Services;

/// <summary>
/// Order matters: record the attempt, debit the wallet, then pay the bank. The debit is reversed only
/// when the bank transfer definitely did not happen. A timeout proves nothing, so those are held as
/// <see cref="Review"/> for a person to settle: refunding them could pay the marshal twice.
/// </summary>
public class CashOutService(
    AppDbContext db,
    IWalletService wallets,
    IFastChannelService payouts,
    ILogger<CashOutService> logger) : ICashOutService
{
    public const string TransactionType = "CashOut";
    public const string Pending = "Pending", Completed = "Completed", Failed = "Failed", Reversed = "Reversed", Review = "Review", Settling = "Settling";

    // Longer than every partner timeout in one attempt added together.
    private static readonly TimeSpan InFlightWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(1);

    // FastChannel answers that mean "no money was sent". Anything else, including 09 (pending), is not proof.
    private static readonly HashSet<string> Rejections =
        [IFastChannelService.NotSentCode, "01", "03", "05", "06", "07", "08", "12", "13"];

    public async Task<ServiceResult> CashOutAsync(int marshalId, decimal amount)
    {
        if (amount <= 0 || decimal.Round(amount, 2) != amount)
            return ServiceResult.Fail("Enter a valid amount.");

        var marshal = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == marshalId && u.Role == "Marshal" && u.IsActive);
        if (string.IsNullOrWhiteSpace(marshal?.UserWalletId))
            return ServiceResult.Fail("Wallet not available.");

        var bank = await db.MarshalBankAccounts.AsNoTracking().FirstOrDefaultAsync(b => b.MarshalId == marshalId);
        if (bank is null)
            return ServiceResult.Fail("No bank account is linked. Add one from your profile.");

        var (cashOut, refusal) = await ClaimAsync(marshalId, amount, bank);
        if (cashOut is null) return ServiceResult.Fail(refusal!);

        var debit = await DebitAsync(cashOut, marshal.UserWalletId, amount);
        if (!debit.Result.Success) return debit.Result;

        var (status, reply) = await PayAsync(cashOut, bank, amount);
        var code = reply?.ResponseHeader?.ResponseCode;

        if (status == HttpStatusCode.OK && code == "00")
        {
            await SetStatusAsync(cashOut, Completed);
            return ServiceResult.Ok("Cash out sent.");
        }

        if (code is not null && Rejections.Contains(code) && (int)status < 500 || code == IFastChannelService.NotSentCode)
            return await ReverseAsync(cashOut, marshal.UserWalletId, debit.TransactionId, reply!.ResponseHeader.ResponseMessage);

        await HoldAsync(cashOut, $"bank transfer not confirmed (HTTP {(int)status}, code {code ?? "none"})");
        return ServiceResult.Fail(
            "Your bank has not confirmed this transfer yet. The money has left your wallet, so do not cash out the same amount again. " +
            $"Quote reference {cashOut.TransactionId} if it does not arrive.");
    }

    /// <summary>
    /// Records the attempt, or refuses when one is already running or was just made. Serializable, so two
    /// requests arriving together cannot both get through, whichever server handles them.
    /// </summary>
    private async Task<(Transaction? CashOut, string? Refusal)> ClaimAsync(int marshalId, decimal amount, MarshalBankAccount bank)
    {
        try
        {
            await using var scope = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

            var now = DateTime.Now;
            var inFlightSince = now - InFlightWindow;
            var repeatSince = now - RepeatWindow;
            var clash = await db.Transactions.AnyAsync(t => t.UserId == marshalId && t.Type == TransactionType
                && ((t.Status == Pending && t.CreatedAt > inFlightSince)
                    || (t.Amount == amount && t.CreatedAt > repeatSince && (t.Status == Completed || t.Status == Review))));
            if (clash)
                return (null, "A cash out is already being processed. Wait a minute before trying again.");

            var cashOut = new Transaction
            {
                UserId = marshalId,
                Type = TransactionType,
                Amount = amount,
                Description = $"Cash out to account ending {bank.AccountNumber[^Math.Min(4, bank.AccountNumber.Length)..]}",
                InternalReference = Guid.NewGuid().ToString("N"),
                Status = Pending,
                CreatedAt = now
            };
            db.Transactions.Add(cashOut);
            await db.SaveChangesAsync();
            await scope.CommitAsync();
            return (cashOut, null);
        }
        catch (Exception ex)
        {
            // Losing the race surfaces as a deadlock. Nothing has moved yet, so refusing is always safe.
            logger.LogWarning(ex, "Cash out for marshal {MarshalId} could not be started", marshalId);
            return (null, "Cash out could not be started. Wait a moment and try again.");
        }
    }

    private async Task<(ServiceResult Result, string TransactionId)> DebitAsync(Transaction cashOut, string walletId, decimal amount)
    {
        WalletTransaction? debit;
        try
        {
            var balance = await wallets.GetBalanceAsync(new GetBalanceRequest { CustomerId = walletId });
            if (balance?.ResponseHeader?.ResponseCode != "00" || balance.Balance < amount)
            {
                await SetStatusAsync(cashOut, Failed);
                return (ServiceResult.Fail(balance?.ResponseHeader?.ResponseCode == "00"
                    ? "Insufficient balance."
                    : "The wallet service is not responding. Try again in a few minutes."), "");
            }

            debit = await wallets.DebitWalletAsync(new DebitWalletRequest
            {
                Amount = amount,
                CustomerId = walletId,
                Description = cashOut.Description,
                TraceId = cashOut.InternalReference!
            });
        }
        catch (Exception ex)
        {
            // The wallet client only throws while signing in, before any debit is sent.
            logger.LogError(ex, "Wallet service unreachable for cash out {CashOutId}", cashOut.TransactionId);
            await SetStatusAsync(cashOut, Failed);
            return (ServiceResult.Fail("The wallet service is not responding. Try again in a few minutes."), "");
        }

        var code = debit?.ResponseHeader?.ResponseCode;
        if (code == "00")
        {
            await db.Transactions.Where(t => t.TransactionId == cashOut.TransactionId)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.ExternalReference, debit!.TransactionId));
            return (ServiceResult.Ok(), debit!.TransactionId);
        }

        // 99 is the client's own "something went wrong", which includes timeouts after the debit was sent.
        if (string.IsNullOrEmpty(code) || code == "99")
        {
            await HoldAsync(cashOut, "wallet debit not confirmed, nothing sent to the bank");
            return (ServiceResult.Fail(
                "Your wallet did not confirm the debit, so nothing was sent to your bank. Check your balance before trying again. " +
                $"Quote reference {cashOut.TransactionId} if money is missing."), "");
        }

        await SetStatusAsync(cashOut, Failed);
        return (ServiceResult.Fail(debit!.ResponseHeader.ResponseMessage ?? "Cash out failed."), "");
    }

    private async Task<(HttpStatusCode Status, FcSinglePostRes? Reply)> PayAsync(Transaction cashOut, MarshalBankAccount bank, decimal amount)
    {
        try
        {
            return await payouts.SinglePostAsync(new TransactionDetails
            {
                CreditAccount = bank.AccountNumber,
                CreditAccountName = bank.AccountName,
                CreditBankCode = bank.BankCode,
                Narration = $"Marshal wallet cashout {cashOut.TransactionId}",
                Amount = amount
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Payout call failed for cash out {CashOutId}", cashOut.TransactionId);
            return (HttpStatusCode.BadGateway, null);
        }
    }

    private async Task<ServiceResult> ReverseAsync(Transaction cashOut, string walletId, string debitId, string? reason)
    {
        if (await TryRefundAsync(cashOut, walletId, debitId))
        {
            await SetStatusAsync(cashOut, Reversed);
            return ServiceResult.Fail($"{reason?.TrimEnd('.') ?? "The bank transfer was refused"}. Your money is back in your wallet.");
        }

        await HoldAsync(cashOut, "bank refused the transfer, wallet refund not confirmed");
        return ServiceResult.Fail(
            $"The bank transfer was refused, and we could not confirm the refund to your wallet. Quote reference {cashOut.TransactionId} to support.");
    }

    private async Task<bool> TryRefundAsync(Transaction cashOut, string walletId, string debitId)
    {
        try
        {
            var refund = await wallets.RefundAsync(new RefundRequest
            {
                CustomerId = walletId,
                TransactionId = debitId,
                Description = $"Cash out {cashOut.TransactionId} was not sent"
            });
            return refund?.ResponseHeader?.ResponseCode == "00";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Reversal call failed for cash out {CashOutId}", cashOut.TransactionId);
            return false;
        }
    }

    public Task<List<Transaction>> GetHeldAsync() =>
        Held().AsNoTracking().Include(t => t.User).OrderBy(t => t.CreatedAt).ToListAsync();

    public Task<ServiceResult> ConfirmPaidAsync(int cashOutId, int adminId) =>
        SettleAsync(cashOutId, adminId, async cashOut =>
        {
            // Without a confirmed debit the bank was never called, so it cannot have been paid.
            if (string.IsNullOrEmpty(cashOut.ExternalReference)) return null;

            await SetStatusAsync(cashOut, Completed, $"confirmed paid by admin #{adminId}");
            return ServiceResult.Ok($"Cash out {cashOutId} marked as paid.");
        });

    public Task<ServiceResult> RefundAsync(int cashOutId, int adminId) =>
        SettleAsync(cashOutId, adminId, async cashOut =>
        {
            if (string.IsNullOrEmpty(cashOut.ExternalReference) || string.IsNullOrEmpty(cashOut.User?.UserWalletId)) return null;

            if (await TryRefundAsync(cashOut, cashOut.User.UserWalletId, cashOut.ExternalReference))
            {
                await SetStatusAsync(cashOut, Reversed, $"refunded by admin #{adminId}");
                return ServiceResult.Ok($"Cash out {cashOutId} refunded to the marshal's wallet.");
            }

            await HoldAsync(cashOut, $"refund by admin #{adminId} not confirmed");
            return ServiceResult.Fail(
                $"The wallet service did not confirm the refund for cash out {cashOutId}. Check the marshal's wallet before trying again.");
        });

    public Task<ServiceResult> CloseAsync(int cashOutId, int adminId) =>
        SettleAsync(cashOutId, adminId, async cashOut =>
        {
            var debited = !string.IsNullOrEmpty(cashOut.ExternalReference);
            await SetStatusAsync(cashOut, debited ? Reversed : Failed, $"closed without a refund by admin #{adminId}");
            return ServiceResult.Ok($"Cash out {cashOutId} closed. No money was moved.");
        });

    /// <summary>
    /// Takes the cash-out out of the queue in one conditional update before acting, so two admins (or a
    /// double click) cannot both refund it. <paramref name="act"/> returns null when it does not apply.
    /// </summary>
    private async Task<ServiceResult> SettleAsync(int cashOutId, int adminId, Func<Transaction, Task<ServiceResult?>> act)
    {
        var cashOut = await Held().AsNoTracking().Include(t => t.User).FirstOrDefaultAsync(t => t.TransactionId == cashOutId);
        var claimed = cashOut is null ? 0 : await Held().Where(t => t.TransactionId == cashOutId)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.Status, Settling).SetProperty(t => t.CompletedAt, DateTime.Now));
        if (claimed == 0) return ServiceResult.Fail($"Cash out {cashOutId} is not waiting for review. Someone may have settled it already.");

        var result = await act(cashOut!);
        if (result is null)
        {
            await SetStatusAsync(cashOut!, Review);
            return ServiceResult.Fail("That is not possible for this cash out, because its wallet debit was never confirmed.");
        }

        logger.LogInformation("Admin {AdminId} settled cash out {CashOutId}: {Outcome}", adminId, cashOutId, result.Message);
        return result;
    }

    // Also picks up attempts the app abandoned midway, once no request can still be working on them.
    private IQueryable<Transaction> Held()
    {
        var abandoned = DateTime.Now - InFlightWindow;
        return db.Transactions.Where(t => t.Type == TransactionType
            && (t.Status == Review
                || (t.Status == Pending && t.CreatedAt < abandoned)
                || (t.Status == Settling && t.CompletedAt < abandoned)));
    }

    private async Task HoldAsync(Transaction cashOut, string why)
    {
        logger.LogError("Cash out {CashOutId} for user {UserId} needs manual review: {Reason}",
            cashOut.TransactionId, cashOut.UserId, why);
        await SetStatusAsync(cashOut, Review, why);
    }

    // Direct updates: a failed save inside the wallet client must not block or ride along with ours.
    private Task SetStatusAsync(Transaction cashOut, string status, string? note = null)
    {
        DateTime? finished = status == Review ? null : DateTime.Now;
        var description = note is null ? cashOut.Description : $"{cashOut.Description.Split(": ")[0]}: {note}";
        return db.Transactions.Where(t => t.TransactionId == cashOut.TransactionId)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.Status, status).SetProperty(t => t.CompletedAt, finished)
                .SetProperty(t => t.Description, description));
    }
}
