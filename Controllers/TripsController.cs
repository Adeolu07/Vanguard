using Microsoft.AspNetCore.Mvc;
using Tripfinity.Interfaces;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;
using Tripfinity.Utilities;

namespace Tripfinity.Controllers;

[Route("Trips/{type}")]
[RequireAuth]
public class TripsController(ITripListingService listings, IBookingService bookings) : ParentController
{
    private const int PageSize = 8;

    // GET /Trips/{type}
    [HttpGet]
    public async Task<IActionResult> Index(string type, int page = 1) => type.ToLowerInvariant() switch
    {
        "bus" => Listing(TransportType.Bus, await listings.GetActiveBusTripsAsync(page, PageSize)),
        "railway" => Listing(TransportType.Railway, await listings.GetActiveRailwayTripsAsync(page, PageSize)),
        "taxi" => Listing(TransportType.Taxi, await listings.GetActiveTaxiTripsAsync(page, PageSize)),
        _ => NotFound()
    };

    // GET /Trips/{type}/{tripId}/Book
    [HttpGet("{tripId:int}/Book")]
    public async Task<IActionResult> Book(string type, int tripId)
    {
        var trip = await bookings.GetTripAsync(type, tripId);
        return trip is null ? NotFound() : View(trip);
    }

    // POST /Trips/{type}/{tripId}/Book
    [HttpPost("{tripId:int}/Book")]
    public async Task<IActionResult> Book(string type, int tripId, int seats)
    {
        if (seats is < 1 or > 50)
        {
            TempData["Error"] = "You can book between 1 and 50 seats at a time.";
            return RedirectToAction(nameof(Book), new { type, tripId });
        }

        var result = await bookings.BookAsync(type, tripId, seats, UserId!.Value);
        if (result.Success)
            return RedirectToAction(nameof(Confirmation), new { type, id = result.Booking!.Id });

        TempData["Error"] = result.Message;
        return RedirectToAction(nameof(Book), new { type, tripId });
    }

    // GET /Trips/{type}/{id}/Confirmation
    [HttpGet("{id:int}/Confirmation")]
    public async Task<IActionResult> Confirmation(string type, int id)
    {
        if (!Enum.TryParse<TransportType>(type, true, out var transport)) return NotFound();

        // Ownership is enforced in the query: a passenger may only see their own booking.
        var booking = await bookings.GetBookingAsync(id, transport, UserId);
        return booking is null ? NotFound() : View(booking);
    }

    private IActionResult Listing<T>(TransportType type, PaginatedList<T> trips) where T : class, ITrip
    {
        ViewBag.Type = type;
        ViewBag.Page = trips.PageIndex;
        ViewBag.TotalPages = trips.TotalPages;
        return View("Index", trips.Cast<ITrip>().ToList());
    }
}
