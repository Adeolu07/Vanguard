using Tripfinity.Interfaces;
using Tripfinity.Models.Data;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Data.Response;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;
using Tripfinity.Models.ViewModels;
using Tripfinity.Utilities;
using Microsoft.EntityFrameworkCore;

namespace Tripfinity.Services;

public class MarshalService : IMarshalService
{
    private readonly AppDbContext _context;
    private readonly IWalletService _walletService;
    private readonly IPayoutAccountVerifier _payouts;

    public MarshalService(AppDbContext context, IWalletService walletService, IPayoutAccountVerifier payouts)
    {
     _context = context;
     _walletService = walletService;
     _payouts = payouts;
    }
        

    public async Task<User?> GetMarshalAsync(int userId)
    {
        var user = await _context.Users.FindAsync(userId);
        return user is { Role: "Marshal" } ? user : null;
    }

    public async Task<IEnumerable<ITrip>?> GetMarshalTripsAsync(int marshalId, string vehicleType)
    {
        return vehicleType switch
        {
            "Bus" => await _context.BusTrips
                .Where(t => t.MarshalId == marshalId)
                .OrderByDescending(t => t.DepartureTime)
                .ToListAsync(),
            "Railway" => await _context.RailwayTrips
                .Where(t => t.MarshalId == marshalId)
                .OrderByDescending(t => t.DepartureTime)
                .ToListAsync(),
            "Taxi" => await _context.TaxiTrips
                .Where(t => t.MarshalId == marshalId)
                .OrderByDescending(t => t.PickupTime)
                .ToListAsync(),
            _ => null
        };
    }
    
    public async Task<string?> GetMarshalWalletIdAsync(Booking booking)
    {
        var marshalId = booking.BusTrip?.MarshalId
                        ?? booking.RailwayTrip?.MarshalId
                        ?? booking.TaxiTrip?.MarshalId;
        if (marshalId == null) return null;
        var marshal = await _context.Users.FindAsync(marshalId.Value);
        return marshal?.UserWalletId;
    }

    public async Task<MarshalWalletViewModel> GetWalletInfoAsync(int userId, int page = 1)
    {
        var marshal = await _context.Users.FindAsync(userId);
        if (marshal is not { Role: "Marshal" } || string.IsNullOrWhiteSpace(marshal.UserWalletId))
            return new MarshalWalletViewModel
            {
                WalletId = null,
                Balance = 0,
                Transactions = new List<TransactionDetailsList>(),
                CurrentPage = page,
                TotalPages = 1,
                HasNext = false,
                HasPrevious = false
            };

        return await _walletService.BuildWalletInfoAsync(marshal.UserWalletId, page);
    }

    public async Task<MarshalDashboardViewModel?> GetMarshalDashboardAsync(int marshalId)
    {
        var marshal = await GetMarshalAsync(marshalId);
        if (marshal == null) return null;

        var vehicleId = marshal.VehicleId;

        var tickets = await _context.Tickets
            .Include(t => t.Booking)
            .ThenInclude(b => b!.User)
            .Where(t => vehicleId != null && t.VehicleId == vehicleId)
            .OrderByDescending(t => t.TripTime)
            .Take(20)
            .ToListAsync();

        return new MarshalDashboardViewModel
        {
            MarshalId = marshal.Id,
            FirstName = marshal.FirstName,
            VehicleType = marshal.VehicleType ?? "",
            VehicleId = marshal.VehicleId ?? "",
            Tickets = tickets
        };
    }

    public async Task<(int Trips, int Scanned, int Pending)> GetTicketStatsAsync(int marshalId, string vehicleId)
    {
        var trips = await _context.BusTrips.CountAsync(t => t.MarshalId == marshalId)
                    + await _context.RailwayTrips.CountAsync(t => t.MarshalId == marshalId)
                    + await _context.TaxiTrips.CountAsync(t => t.MarshalId == marshalId);
        var tickets = _context.Tickets.Where(t => t.VehicleId == vehicleId);

        return (trips,
            await tickets.CountAsync(t => t.Status == TicketStatus.Validated),
            await tickets.CountAsync(t => t.Status == TicketStatus.Issued));
    }

    public async Task<MarshalBankAccount?> GetBankAccountAsync(int userId) =>
        await _context.MarshalBankAccounts.FindAsync(userId);

    public async Task<ServiceResult> AddBankAccountAsync(int userId, string accountNumber, string bankCode)
    {
        var marshal = await GetMarshalAsync(userId);
        if (marshal == null) return ServiceResult.Fail("Marshal not found.");

        accountNumber = accountNumber?.Trim() ?? "";
        var check = await _payouts.VerifyAsync(accountNumber, bankCode ?? "", marshal.FirstName, marshal.LastName);
        if (!check.Success) return check;

        var bankName = Banks.GetBankName(bankCode)!;
        var existing = await _context.MarshalBankAccounts.FindAsync(userId);
        if (existing == null)
        {
            _context.MarshalBankAccounts.Add(new MarshalBankAccount
            {
                MarshalId = userId,
                AccountNumber = accountNumber,
                BankCode = bankCode!,
                BankName = bankName,
                AccountName = check.Message,
                FirstName = marshal.FirstName,
                LastName = marshal.LastName,
                CreatedAt = DateTime.UtcNow
            });
        }
        else
        {
            existing.AccountNumber = accountNumber;
            existing.BankCode = bankCode!;
            existing.BankName = bankName;
            existing.AccountName = check.Message;
        }

        await _context.SaveChangesAsync();
        return ServiceResult.Ok("Bank account verified and saved.");
    }

    public async Task<TripDetailViewModel?> GetTripDetailAsync(int tripId, int marshalId, string vehicleType)
    {
        if (!Enum.TryParse<TransportType>(vehicleType, true, out var type)) return null;

        ITrip? trip = type switch
        {
            TransportType.Bus => await _context.BusTrips.FindAsync(tripId),
            TransportType.Railway => await _context.RailwayTrips.FindAsync(tripId),
            _ => await _context.TaxiTrips.FindAsync(tripId)
        };
        if (trip is null || trip.MarshalId != marshalId) return null;

        var bookings = await _context.Bookings
            .Include(b => b.User)
            .Where(b => type == TransportType.Bus ? b.BusTripId == tripId
                : type == TransportType.Railway ? b.RailwayTripId == tripId
                : b.TaxiTripId == tripId)
            .ToListAsync();

        var bookingIds = bookings.Select(b => b.Id).ToList();
        var tickets = await _context.Tickets
            .Where(t => bookingIds.Contains(t.BookingId))
            .ToDictionaryAsync(t => t.BookingId, t => t.Status.ToString());

        return new TripDetailViewModel
        {
            TripId = tripId,
            TransportType = type.ToString(),
            Route = $"{trip.Origin()} → {trip.Terminus()}",
            DepartureTime = trip.LeavesAt(),
            Status = trip.Status.ToString(),
            Passengers = bookings.Select(b => new TripPassenger
            {
                PassengerName = b.User != null ? $"{b.User.FirstName} {b.User.LastName}" : "Unknown",
                Seats = b.NumberOfSeats,
                BookingStatus = b.Status.ToString(),
                HasTicket = tickets.ContainsKey(b.Id),
                TicketStatus = tickets.GetValueOrDefault(b.Id, "None")
            }).ToList()
        };
    }
}
