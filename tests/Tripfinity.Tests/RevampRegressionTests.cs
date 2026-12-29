using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;
using Tripfinity.Services;

namespace Tripfinity.Tests;

public class RevampRegressionTests
{
    private static TicketService Tickets(TestDatabase db) =>
        new(db.Context, NullLogger<TicketService>.Instance, TestDataProtection.CreatePayload(), TestDataProtection.Configuration());

    private static async Task<BusTrip> AddTripAsync(TestDatabase db, User marshal, DateTime leaves, TripStatus status)
    {
        var trip = new BusTrip
        {
            From = "Lagos", Destination = "Ibadan", Price = 500m, TotalSeats = 5, AvailableSeats = 5,
            DepartureTime = leaves, VehicleId = "VEH-BUS-1", MarshalId = marshal.Id, Status = status
        };
        db.Context.BusTrips.Add(trip);
        await db.Context.SaveChangesAsync();
        return trip;
    }

    [Fact]
    public void Email_template_contains_the_real_link()
    {
        var html = EmailService.Template("Hi", "Body", "Confirm", "https://host/confirm?userId=1&token=abc", "Note");

        Assert.Contains("href=\"https://host/confirm?userId=1&amp;token=abc\"", html);
        Assert.DoesNotContain("{", html);
    }

    [Theory]
    [InlineData(TripStatus.Cancelled, 24)]
    [InlineData(TripStatus.InProgress, 24)]
    [InlineData(TripStatus.Inactive, -1)]
    public async Task Closed_trips_cannot_be_booked_or_charged(TripStatus status, int hoursFromNow)
    {
        using var db = new TestDatabase();
        var user = await db.AddUserAsync("rider@example.com", "CorrectHorse1");
        var trip = await AddTripAsync(db, user, DateTime.Now.AddHours(hoursFromNow), status);
        var payments = new FakePaymentService(succeed: true);
        var service = new BookingService(db.Context, Tickets(db), payments, NullLogger<BookingService>.Instance);

        var result = await service.BookAsync("bus", trip.Id, 1, user.Id);

        Assert.False(result.Success);
        Assert.Equal(0, payments.PaymentAttempts);
        Assert.Equal(5, await db.Context.BusTrips.Select(t => t.AvailableSeats).SingleAsync());
    }

    [Fact]
    public async Task Upcoming_bookings_are_chosen_by_departure_not_booking_date()
    {
        using var db = new TestDatabase();
        var user = await db.AddUserAsync("rider@example.com", "CorrectHorse1");
        var next = await AddTripAsync(db, user, DateTime.Now.AddDays(1), TripStatus.Inactive);
        var past = await AddTripAsync(db, user, DateTime.Now.AddDays(-1), TripStatus.Completed);
        foreach (var trip in new[] { next, past })
            db.Context.Bookings.Add(new Booking
            {
                UserId = user.Id, BusTripId = trip.Id, TransportType = TransportType.Bus, TotalAmount = 500m,
                Status = BookingStatus.Confirmed, BookingDate = DateTime.Now.AddDays(-2)
            });
        await db.Context.SaveChangesAsync();
        var wallet = new UnusedWalletService();
        var service = new PassengerService(db.Context, wallet, NullLogger<PassengerService>.Instance, Tickets(db),
            new WalletProvisioner(wallet, NullLogger<WalletProvisioner>.Instance));

        var upcoming = await service.GetUpcomingBookingsAsync(user.Id);

        Assert.Equal(next.Id, Assert.Single(upcoming).BusTripId);
    }

    [Fact]
    public async Task Completed_trips_cannot_be_cancelled_for_refunds()
    {
        using var db = new TestDatabase();
        var marshal = await db.AddUserAsync("m@example.com", "CorrectHorse1", role: "Marshal");
        var trip = await AddTripAsync(db, marshal, DateTime.Now.AddDays(-1), TripStatus.Completed);
        var bookings = new BookingService(db.Context, Tickets(db), new FakePaymentService(true), NullLogger<BookingService>.Instance);
        var service = new TripService(db.Context, bookings, NullLogger<TripService>.Instance);

        Assert.False((await service.CancelTripAsync(TransportType.Bus, trip.Id, marshal.Id, "late")).Success);
        Assert.Equal(TripStatus.Completed, trip.Status);
    }
}
