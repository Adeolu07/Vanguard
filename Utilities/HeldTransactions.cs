using Microsoft.EntityFrameworkCore;
using Tripfinity.Models.Data;
using Tripfinity.Models.Tables;
using Tripfinity.Services;

namespace Tripfinity.Utilities;

/// <summary>Finds money movements a person has to settle, and hands each one to a single admin at a time.</summary>
public static class HeldTransactions
{
    // Longer than every partner timeout in one attempt added together.
    public static readonly TimeSpan InFlightWindow = TimeSpan.FromMinutes(10);

    /// <summary>Unconfirmed ones, plus any the app abandoned midway once no request can still be working on them.</summary>
    public static IQueryable<Transaction> Held(this AppDbContext db, params string[] types)
    {
        var wanted = types.ToList();
        var abandoned = DateTime.Now - InFlightWindow;
        return db.Transactions.Where(t => wanted.Contains(t.Type)
            && (t.Status == CashOutService.Review
                || (t.Status == CashOutService.Pending && t.CreatedAt < abandoned)
                || (t.Status == CashOutService.Settling && t.CompletedAt < abandoned)));
    }

    public static Task<List<Transaction>> ListHeldAsync(this AppDbContext db, params string[] types) =>
        db.Held(types).AsNoTracking().Include(t => t.User).OrderBy(t => t.CreatedAt).ToListAsync();

    /// <summary>
    /// Takes one out of the queue with a single conditional update, so two admins (or a double click)
    /// cannot both move its money. Null when it is not waiting any more.
    /// </summary>
    public static async Task<Transaction?> ClaimHeldAsync(this AppDbContext db, int id, params string[] types)
    {
        var held = await db.Held(types).AsNoTracking().Include(t => t.User).FirstOrDefaultAsync(t => t.TransactionId == id);
        if (held is null) return null;

        var claimed = await db.Held(types).Where(t => t.TransactionId == id).ExecuteUpdateAsync(set => set
            .SetProperty(t => t.Status, CashOutService.Settling).SetProperty(t => t.CompletedAt, DateTime.Now));
        return claimed == 1 ? held : null;
    }

    /// <summary>Descriptions read "what it was: latest note". This replaces the note.</summary>
    public static string WithNote(this Transaction transaction, string note) =>
        $"{transaction.Description.Split(": ")[0]}: {note}";
}
