using Tripfinity.Interfaces;
using Tripfinity.Models.Data;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;
using Tripfinity.Models.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Tripfinity.Services;

public class AdminService : IAdminService
{
    private readonly AppDbContext _context;
    private readonly IWalletService _walletService;
    private readonly string? _commissionEmail;

    public AdminService(AppDbContext context, IWalletService walletService, IConfiguration configuration)
    {
        _context = context;
        _walletService = walletService;
        _commissionEmail = configuration["Commission:AdminEmail"]?.Trim();
    }

    /// <summary>
    /// The wallet that collects commission: the admin named in Commission:AdminEmail, or the longest-standing
    /// admin with a wallet when that is not set. A name that matches nobody returns null, so a typo stops
    /// bookings instead of quietly paying someone else.
    /// </summary>
    public async Task<string?> GetAdminWalletIdAsync()
    {
        var admins = _context.Users.Where(u => u.Role == "Admin" && u.UserWalletId != null && u.UserWalletId != "");
        if (!string.IsNullOrEmpty(_commissionEmail))
            admins = admins.Where(u => u.Email == _commissionEmail);

        return await admins.OrderBy(u => u.Id).Select(u => u.UserWalletId).FirstOrDefaultAsync();
    }

    public Task<MarshalWalletViewModel> GetAdminWalletInfoAsync(string walletId, int page) =>
        _walletService.BuildWalletInfoAsync(walletId, page);

    public async Task<bool> IsAdminAsync(int userId)
    {
        var user = await _context.Users.FindAsync(userId);
        return user?.Role == "Admin";
    }

    public async Task<List<T>> GetAllTripsAsync<T>() where T : class, ITrip
    {
        var trips = await _context.Set<T>().ToListAsync();
        return trips.OrderByDescending(trip=> trip.CreatedAt).ToList();
    }
    
    public async Task<List<Booking>> GetAllBookingsAsync()
    {
        return await _context.Bookings
            .Include(b => b.User)
            .Include(b => b.BusTrip)
            .Include(b => b.RailwayTrip)
            .Include(b => b.TaxiTrip)
            .OrderByDescending(b => b.BookingDate)
            .ToListAsync();
    }

    public async Task<(int Passengers, int Marshals, int ConfirmedBookings, decimal Revenue)> GetOverviewAsync()
    {
        var totals = await _context.Bookings
            .Where(b => b.Status == BookingStatus.Confirmed)
            .Select(b => b.TotalAmount)
            .ToListAsync();

        return (await _context.Users.CountAsync(u => u.Role == "Passenger"),
            await _context.Users.CountAsync(u => u.Role == "Marshal"),
            totals.Count,
            totals.Sum());
    }
}
