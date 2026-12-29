using System.Diagnostics;
using Tripfinity.Interfaces;
using Tripfinity.Models.Data;
using Tripfinity.Models.ViewModels;
using Microsoft.AspNetCore.Mvc;

namespace Tripfinity.Controllers;

public class HomeController : ParentController
{
    private readonly IPassengerService _passenger;
    private readonly ILogger<HomeController> _logger;
    private readonly IMarshalService _marshalService;

    public HomeController(IPassengerService passenger, ILogger<HomeController> logger , IMarshalService marshalService)
    {
        _passenger = passenger;
        _marshalService = marshalService;
        _logger = logger;
    }

    public IActionResult Index()
    {
        if (IsAuthenticated)
            return RedirectToHome();
        return View();
    }
    public IActionResult Privacy() => View();
    public IActionResult Terms() => View();
    
    
    public async Task<IActionResult> Wallet(int page = 1)
    {
        _logger.LogInformation("GET /Wallet");
        if (!IsAuthenticated)
            return RedirectToLogin();

        if (Role is "Marshal" or "Admin")
            return RedirectToAction("Wallet", Role);

        var user = await _passenger.GetPassengerAsync(UserId!.Value);
        if (user is null) 
            return RedirectToLogin();
        
        ViewBag.WalletId = user.UserWalletId;
        var transactions = await _passenger.GetWalletTransactions(UserId!.Value, page);
        return View(transactions);
    }
    
    public async Task<IActionResult> Dashboard()
    {
        if (!IsAuthenticated) 
            return RedirectToLogin();

        if (Role != "Passenger")
            return RedirectToHome();

        var passenger = await _passenger.GetPassengerAsync(UserId!.Value);
        if (passenger is null)
            return RedirectToLogin();

        // The balance is loaded by the page, so a slow wallet service never blocks it.
        ViewBag.FirstName = passenger.FirstName;
        ViewBag.HasWallet = !string.IsNullOrWhiteSpace(passenger.UserWalletId);
        return View(await _passenger.GetUpcomingBookingsAsync(passenger.Id));
    }

    public async Task<IActionResult> Profile()
    {
        if (!IsAuthenticated) return RedirectToLogin();

        var user = await _passenger.GetUserByIdAsync(UserId!.Value);
        if (user is null) return RedirectToLogin();

        if (user.Role == "Marshal")
            ViewBag.MarshalBankAccount = await _marshalService.GetBankAccountAsync(user.Id);

        return View(user);
    }
    
    [HttpPost("profile")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateProfile(UpdateProfileModel model)
    {
        if (!IsAuthenticated) return RedirectToLogin();

        if (!ModelState.IsValid)
        {
            TempData["Error"] = "Enter your first name, last name and a valid phone number.";
            return RedirectToAction("Profile");
        }

        var ok = await _passenger.UpdateUserProfileAsync(UserId!.Value, model);
        if (ok) HttpContext.Session.SetString("FirstName", model.FirstName);
        TempData[ok ? "Success" : "Error"] = ok
            ? "Profile updated successfully."
            : "Failed to update profile.";

        return RedirectToAction("Profile");
    }
    
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddBankAccount(string accountNumber, string bankCode)
    {
        if (UserId is not { } userId) return RedirectToLogin();

        var result = await _marshalService.AddBankAccountAsync(userId, accountNumber, bankCode);
        TempData[result.Success ? "Success" : "Error"] = result.Message;
        return RedirectToAction("Profile");
    }

    /// <summary>
    /// Finishes wallet setup for a confirmed account whose wallet could not be
    /// created at sign-up (wallet service unavailable). Safe to retry.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateWallet()
    {
        if (!IsAuthenticated) return RedirectToLogin();

        var result = await _passenger.CreateWalletIfMissingAsync(UserId!.Value);
        TempData[result.Success ? "Success" : "Error"] = result.Message;

        if (HttpContext.Session.GetString("Role") == "Marshal")
            return RedirectToAction("Wallet", "Marshal");

        return RedirectToAction("Wallet");
    }

    // Re-executed for failed POSTs too, so it must not demand a token of its own.
    [IgnoreAntiforgeryToken]
    public IActionResult Error(int statusCode = 500)
    {
        // Only the status code is accepted from the caller: echoing free text from
        // the query string would let anyone render arbitrary copy (e.g. a fake
        // "session expired, sign in here" page) on our own domain.
        var (code, title, detail) = statusCode switch
        {
            404 => (404, "Page not found",
                "The page you are looking for might have been removed, had its name changed, or is temporarily unavailable."),
            403 => (403, "Access denied", "You do not have permission to view this page."),
            503 => (503, "Service unavailable",
                "We're experiencing technical difficulties. Please try again in a few minutes."),
            400 => (400, "That request could not be processed", "The page may have expired. Go back, refresh and try again."),
            429 => (429, "Too many attempts", "Please wait a minute before trying again."),
            _ => (500, "Something went wrong",
                "Something went wrong on our end. Please try again later or contact support if the problem persists.")
        };

        Response.StatusCode = code;
        ViewBag.StatusCode = code;
        ViewBag.Title = title;
        ViewBag.Detail = detail;
        return View();
    }
}