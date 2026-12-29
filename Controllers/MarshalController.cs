using Tripfinity.Interfaces;
using Tripfinity.Models.Data.Requests;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;
using Tripfinity.Utilities;
using Microsoft.AspNetCore.Mvc;

namespace Tripfinity.Controllers;

[Route("marshal")]
[MarshalOnly]
public class MarshalController : Controller
{
    private readonly ITripService _tripService;
    private readonly ITicketService _ticketService;
    private readonly IMarshalService _marshalService;
    private readonly ICashOutService _cashOutService;

    public MarshalController(ITripService tripService, ITicketService ticketService, IMarshalService marshalService,
        ICashOutService cashOutService)
    {
        _tripService = tripService;
        _ticketService = ticketService;
        _marshalService = marshalService;
        _cashOutService = cashOutService;
    }

    private int? MarshalId => HttpContext.Session.GetInt32("marshalId");

    private string? MarshalVehicleType => HttpContext.Session.GetString("marshalVehicleType");
    private string? MarshalVehicleId => HttpContext.Session.GetString("marshalVehicleId");
    private IActionResult RedirectToMarshalLogin() => RedirectToAction("MarshalSignIn", "Auth");

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        if (MarshalId is null)
            return RedirectToMarshalLogin();

        var dashboard = await _marshalService.GetMarshalDashboardAsync(MarshalId.Value);
        if (dashboard is null)
            return RedirectToMarshalLogin();
        
        ViewBag.Stats = await _marshalService.GetTicketStatsAsync(dashboard.MarshalId, dashboard.VehicleId);
        return View(dashboard);
    }

    [HttpGet("create/{type}")]
    public IActionResult CreateTrip(string type)
    {
        if (MarshalId is null)
            return RedirectToMarshalLogin();
    
        // A default the form will accept: trips must be at least an hour ahead.
        var start = DateTime.Today.AddHours(DateTime.Now.Hour + 2);
        return type.ToLower() switch
        {
            "bus" => View("CreateBus", new CreateBusTripRequest { DepartureTime = start }),
            "railway" => View("CreateRailway", new CreateRailwayTripRequest { DepartureTime = start }),
            "taxi" => View("CreateTaxi", new CreateTaxiTripRequest { PickupTime = start }),
            _ => NotFound()
        };
    }

    [HttpPost("create/bus")]
    public async Task<IActionResult> CreateBus(CreateBusTripRequest request)
    {
        if (MarshalId is null || MarshalVehicleId is null)
            return RedirectToMarshalLogin();

        if (!ModelState.IsValid)
        {
            return View("CreateBus", request);
        }

        var busTrip = await _tripService.CreateBusTripAsync(request, MarshalId.Value, MarshalVehicleId);
        if (busTrip is null)
        {
            ModelState.AddModelError("", "Available seats cannot exceed total seats");
            return View("CreateBus", request);
        }
        TempData["Success"] = "Bus trip created.";
        return RedirectToAction("MyTrips");
    }

    [HttpPost("create/railway")]
    public async Task<IActionResult> CreateRailway(CreateRailwayTripRequest request)
    {
        if (MarshalId is null || MarshalVehicleId is null)
            return RedirectToMarshalLogin();

        if (!ModelState.IsValid)
        {
            return View("CreateRailway", request);
        }

        var railwayTrip = await _tripService.CreateRailwayTripAsync(request, MarshalId.Value, MarshalVehicleId);
        if (railwayTrip is null)
        {
            ModelState.AddModelError("", "Available seats cannot exceed total seats.");
            return View("CreateRailway", request);
        }
        TempData["Success"] = "Railway trip created.";
        return RedirectToAction("MyTrips");
    }

    [HttpPost("create/taxi")]
    public async Task<IActionResult> CreateTaxi(CreateTaxiTripRequest req)
    {
        if (MarshalId is null || MarshalVehicleId is null)
            return RedirectToMarshalLogin();

        if (!ModelState.IsValid)
        {
            return View("CreateTaxi", req);
        }

        var taxiTrip = await _tripService.CreateTaxiTripAsync(req, MarshalId.Value, MarshalVehicleId);
        if (taxiTrip is null)
        {
            ModelState.AddModelError("", "Passengers cannot exceed 4.");
            return View("CreateTaxi", req);
        }
        TempData["Success"] = "Taxi trip created.";
        return RedirectToAction("MyTrips");
    }

    [HttpGet("trips")]
    public async Task<IActionResult> MyTrips()
    {
        if (MarshalId is null || MarshalVehicleType is null)
            return RedirectToMarshalLogin();

        ViewBag.VehicleType = MarshalVehicleType;
        var trips = await _marshalService.GetMarshalTripsAsync(MarshalId.Value, MarshalVehicleType);
        return View("MyTrips", trips ?? Array.Empty<ITrip>());
    }

    [HttpPost("trips/cancel")]
    public async Task<IActionResult> CancelTrip(string transportType, int tripId, string reason)
    {
        if (MarshalId is null)
            return RedirectToMarshalLogin();

        if (!Enum.TryParse<TransportType>(transportType, out var type))
        {
            TempData["Error"] = "Invalid transport type.";
            return RedirectToAction("MyTrips");
        }

        var ok = await _tripService.CancelTripAsync(type, tripId, MarshalId.Value, reason);
        TempData[ok ? "Success" : "Error"] = ok ? "Trip cancelled and passengers refunded." : "That trip cannot be cancelled.";
        return RedirectToAction("MyTrips");
    }

    [HttpGet("scan")]
    public IActionResult Scan()
    {
        if (MarshalId is null)
            return RedirectToMarshalLogin();
        return View("Scan");
    }

    [HttpPost("scan")]
    public async Task<IActionResult> Scan(string ticketCode)
    {
        if (MarshalId is null)
            return RedirectToMarshalLogin();

        if (string.IsNullOrWhiteSpace(ticketCode))
        {
            ViewBag.ScanError = "No ticket code provided.";
            return View("Scan");
        }
        
        var result = await _ticketService.ValidateTicketAsync(ticketCode.Trim(), MarshalId.Value, MarshalVehicleId!);

        if (!result.Success)
        { // Handle duplicate scans separately for clearer feedback
            if (result.Ticket?.Status == TicketStatus.Validated)
            {
                ViewBag.ScanError = result.Message;
                ViewBag.ValidatedTicket = result.Ticket;
            }
            else
            {
                ViewBag.ScanError = result.Message;
            }
        }
        else
        {
            ViewBag.ValidatedTicket = result.Ticket;
        }
        return View("Scan");
    }

    [HttpGet("wallet")]
    public async Task<IActionResult> Wallet(int page = 1)
    {
        var userId = HttpContext.Session.GetInt32("userId");
        if (userId == null) 
            return RedirectToAction("MarshalSignIn", "Auth");

        var model = await _marshalService.GetWalletInfoAsync(userId.Value, page);
        return View(model);
    }
    
    [HttpGet("wallet/bankaccount")]
    public async Task<IActionResult> BankAccount()
    {
        var userId = HttpContext.Session.GetInt32("userId");
        if (userId == null) return Unauthorized(new { message = "Not signed in." });

        var account = await _marshalService.GetBankAccountAsync(userId.Value);
        if (account == null) return NotFound(new { message = "No bank account linked. Add one from your profile." });

        return Ok(new
        {
            accountNumber = account.AccountNumber,
            accountName = account.AccountName,
            bankName = account.BankName,
            bankCode = account.BankCode
        });
    }
    
        [HttpPost("wallet/cashout")]
        public async Task<IActionResult> CashOut([FromBody] CashoutRequest request)
        {
            var userId = HttpContext.Session.GetInt32("userId");
            if (userId == null) return Unauthorized(new { message = "Not signed in." });

            var result = await _cashOutService.CashOutAsync(userId.Value, request.Amount);
            if (!result.Success) return BadRequest(new { message = result.Message });

            return Ok(new { success = true, message = result.Message });
        }
    
        [HttpGet("trips/{id:int}")]
        public async Task<IActionResult> TripDetail(int id)
        {
            if (MarshalId is null || MarshalVehicleType is null) return RedirectToMarshalLogin();

            var model = await _marshalService.GetTripDetailAsync(id, MarshalId.Value, MarshalVehicleType);
            if (model is null) return NotFound();

            return View("TripDetail", model);
        }
        
        [HttpPost("trips/{id:int}/commence")]
        public async Task<IActionResult> CommenceTrip(int id)
        {
            if (MarshalId is null || MarshalVehicleType is null) return RedirectToMarshalLogin();
            if (!Enum.TryParse<TransportType>(MarshalVehicleType, out var transportType)) return BadRequest("Invalid vehicle type");

            var success = await _tripService.CommenceTripAsync(transportType, id, MarshalId.Value);
            if (!success)
            {
                TempData["Error"] = "Unable to commence trip. It may already be in progress or cancelled.";
                return RedirectToAction("TripDetail", new { id });
            }

            TempData["Success"] = "Trip commenced successfully. Unvalidated tickets are now expired.";
            return RedirectToAction("TripDetail", new { id });
        }
        
    
        [HttpPost("trips/{id:int}/end")]
        public async Task<IActionResult> EndTrip(int id)
        {
            if (MarshalId is null || MarshalVehicleType is null) return RedirectToMarshalLogin();
            if (!Enum.TryParse<TransportType>(MarshalVehicleType, out var transportType)) return BadRequest("Invalid vehicle type");

            var success = await _tripService.EndTripAsync(transportType, id, MarshalId.Value);
            if (!success)
            {
                TempData["Error"] = "Unable to end trip. It may already be completed or was never commenced.";
                return RedirectToAction("TripDetail", new { id });
            }

            TempData["Success"] = "Trip ended successfully.";
            return RedirectToAction("TripDetail", new { id });
        }
}