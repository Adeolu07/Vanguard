using Tripfinity.Interfaces;
using Tripfinity.Models.Tables;
using Tripfinity.Models.ViewModels;
using Tripfinity.Utilities;
using Microsoft.AspNetCore.Mvc;

namespace Tripfinity.Controllers;

[Route("admin")]
[ServiceFilter(typeof(AdminOnlyFilter))]
public class AdminController : ParentController
{
    private readonly IAdminService _adminService;
    private readonly ICashOutService _cashOuts;

    public AdminController(IAdminService adminService, ICashOutService cashOuts)
    {
        _adminService = adminService;
        _cashOuts = cashOuts;
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        ViewBag.Overview = await _adminService.GetOverviewAsync();
        ViewBag.Held = (await _cashOuts.GetHeldAsync()).Count;
        return View((await _adminService.GetAllBookingsAsync()).Take(8).ToList());
    }

    [HttpGet("wallet")]
    public async Task<IActionResult> Wallet(int page = 1)
    {
        var walletId = await _adminService.GetAdminWalletIdAsync();
        if (walletId == null)
        {
            TempData["Error"] = "Admin wallet not found.";
            return RedirectToAction("Index");
        }

        var model = await _adminService.GetAdminWalletInfoAsync(walletId, page);
        return View(model);
    }

    [HttpGet("cashouts")]
    public async Task<IActionResult> CashOuts() => View(await _cashOuts.GetHeldAsync());

    [HttpPost("cashouts/{id:int}/{outcome}")]
    public async Task<IActionResult> SettleCashOut(int id, string outcome)
    {
        var admin = UserId!.Value; // AdminOnlyFilter has already checked it
        var settled = outcome switch
        {
            "paid" => _cashOuts.ConfirmPaidAsync(id, admin),
            "refund" => _cashOuts.RefundAsync(id, admin),
            "close" => _cashOuts.CloseAsync(id, admin),
            _ => null
        };
        if (settled is null) return NotFound();

        var result = await settled;
        TempData[result.Success ? "Success" : "Error"] = result.Message;
        return RedirectToAction("CashOuts");
    }

    [HttpGet("trips")]
    public async Task<IActionResult> Trips()
    {
        var trips = new List<ITrip>();
        trips.AddRange(await _adminService.GetAllTripsAsync<BusTrip>());
        trips.AddRange(await _adminService.GetAllTripsAsync<RailwayTrip>());
        trips.AddRange(await _adminService.GetAllTripsAsync<TaxiTrip>());
        return View(trips.OrderByDescending(t => t.LeavesAt()).ToList());
    }

    [HttpGet("bookings")]
    public async Task<IActionResult> Bookings()
    {
        var bookings = await _adminService.GetAllBookingsAsync();
        return View(bookings);
    }
}