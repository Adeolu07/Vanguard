using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;

namespace Tripfinity.Utilities;

/// <summary>
/// Reads the fields the three trip tables name differently, so views and
/// services do not each repeat a bus/train/taxi branch.
/// </summary>
public static class TripDisplay
{
    public static ITrip? Trip(this Booking booking) =>
        (ITrip?)booking.BusTrip ?? (ITrip?)booking.RailwayTrip ?? booking.TaxiTrip;

    public static string Origin(this ITrip trip) => trip switch
    {
        BusTrip b => b.From,
        RailwayTrip r => r.From,
        TaxiTrip t => t.PickupLocation,
        _ => ""
    };

    public static string Terminus(this ITrip trip) => trip switch
    {
        BusTrip b => b.Destination,
        RailwayTrip r => r.Destination,
        TaxiTrip t => t.DropoffLocation,
        _ => ""
    };

    public static DateTime LeavesAt(this ITrip trip) => trip switch
    {
        BusTrip b => b.DepartureTime,
        RailwayTrip r => r.DepartureTime,
        TaxiTrip t => t.PickupTime,
        _ => DateTime.MinValue
    };

    public static int Capacity(this ITrip trip) => trip switch
    {
        BusTrip b => b.TotalSeats,
        RailwayTrip r => r.TotalSeats,
        TaxiTrip t => t.MaxPassengers,
        _ => 0
    };

    public static TransportType Kind(this ITrip trip) => trip switch
    {
        BusTrip => TransportType.Bus,
        RailwayTrip => TransportType.Railway,
        _ => TransportType.Taxi
    };

    /// <summary>A taxi is hired whole; bus and train fares are per seat.</summary>
    public static bool IsFlatFare(this ITrip trip) => trip is TaxiTrip;

    public static bool IsOpenForBooking(this ITrip trip) =>
        trip.Status == TripStatus.Inactive && trip.LeavesAt() > DateTime.Now;

    public static string Label(this TransportType type) => type == TransportType.Railway ? "Train" : type.ToString();

    public static string Label(this TripStatus status) => status switch
    {
        TripStatus.Inactive => "Scheduled",
        TripStatus.InProgress => "In progress",
        _ => status.ToString()
    };

    public static string Naira(this decimal amount) => "₦" + amount.ToString("N2");
}
