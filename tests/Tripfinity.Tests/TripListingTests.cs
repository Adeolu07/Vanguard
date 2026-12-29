using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Tripfinity.Models.Data;
using Tripfinity.Models.Tables;
using Tripfinity.Services;
using Tripfinity.Utilities;

namespace Tripfinity.Tests;

public class TripListingTests
{
    [Fact]
    public async Task Trips_that_have_left_are_not_listed()
    {
        using var db = new TestDatabase();
        var marshal = await db.AddUserAsync("marshal@example.com", "CorrectHorse1", "Marshal", walletId: "m");
        foreach (var minutes in new[] { -30, 30 })
            db.Context.BusTrips.Add(new BusTrip
            {
                From = "Lagos", Destination = $"{minutes}", Price = 500m, TotalSeats = 5, AvailableSeats = 5, VehicleId = "V",
                MarshalId = marshal.Id, DepartureTime = DateTime.Now.AddMinutes(minutes), CreatedAt = DateTime.Now
            });
        await db.Context.SaveChangesAsync();

        var listed = await new TripListingService(db.Context).GetActiveBusTripsAsync(1, 10);

        Assert.Equal("30", Assert.Single(listed).Destination);
    }

    [Fact]
    public async Task Time_filters_use_the_apps_clock_and_not_the_database_servers()
    {
        var sql = new List<string>();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=127.0.0.1,1;Connect Timeout=1;Encrypt=false;ConnectRetryCount=0")
            .LogTo(sql.Add).EnableSensitiveDataLogging().Options);
        var service = new TripListingService(context);

        // There is no server: only the generated SQL matters.
        await Assert.ThrowsAnyAsync<Exception>(() => service.GetActiveBusTripsAsync(1, 10));
        await Assert.ThrowsAnyAsync<Exception>(() => service.GetActiveRailwayTripsAsync(1, 10));
        await Assert.ThrowsAnyAsync<Exception>(() => service.GetActiveTaxiTripsAsync(1, 10));

        await Assert.ThrowsAnyAsync<Exception>(() => new PassengerService(context, new UnusedWalletService(),
            NullLogger<PassengerService>.Instance, null!, null!).GetUpcomingBookingsAsync(1));
        var tokens = new ExternalTokenStore(context, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<ExternalTokenStore>.Instance, new EphemeralDataProtectionProvider());
        await Assert.ThrowsAnyAsync<Exception>(() => tokens.GetTokenAsync("x", () => throw new InvalidOperationException()));
        await Assert.ThrowsAnyAsync<Exception>(() => tokens.GetCredentialAsync("x", () => throw new InvalidOperationException()));

        // The two token queries are identical, so they are compiled once.
        Assert.Equal(5, sql.Count(line => line.Contains("Compiling query expression")));
        Assert.DoesNotContain(sql, line => line.Contains("GETDATE()"));
    }
}
