using Tripfinity.Interfaces;
using Tripfinity.Models.Data;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;
using Tripfinity.Utilities;

namespace Tripfinity.Services;

/// <remarks>
/// The time is read before each query on purpose. Inside one, DateTime.Now becomes the database server's clock,
/// which may be in another time zone and would keep showing trips that have left.
/// </remarks>
public class TripListingService : ITripListingService
{
    private readonly AppDbContext _context;

    public TripListingService(AppDbContext context) => _context = context;

    public async Task<PaginatedList<BusTrip>> GetActiveBusTripsAsync(int page, int pageSize)
    {
        var now = DateTime.Now;
        var query = _context.BusTrips
            .Where(t => t.Status == TripStatus.Inactive && t.DepartureTime > now)
            .OrderBy(t => t.DepartureTime);
        return await PaginatedList<BusTrip>.CreateAsync(query, page, pageSize);
    }

    public async Task<PaginatedList<RailwayTrip>> GetActiveRailwayTripsAsync(int page, int pageSize)
    {
        var now = DateTime.Now;
        var query = _context.RailwayTrips
            .Where(t => t.Status == TripStatus.Inactive && t.DepartureTime > now)
            .OrderBy(t => t.DepartureTime);
        return await PaginatedList<RailwayTrip>.CreateAsync(query, page, pageSize);
    }

    public async Task<PaginatedList<TaxiTrip>> GetActiveTaxiTripsAsync(int page, int pageSize)
    {
        var now = DateTime.Now;
        var query = _context.TaxiTrips
            .Where(t => t.Status == TripStatus.Inactive && t.PickupTime > now)
            .OrderBy(t => t.PickupTime);
        return await PaginatedList<TaxiTrip>.CreateAsync(query, page, pageSize);
    }
}