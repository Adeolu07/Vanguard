using Microsoft.AspNetCore.Mvc;

namespace Tripfinity.Controllers;

public class ParentController : Controller
{
    protected int? UserId => HttpContext.Session.GetInt32("userId");
    protected string? Role => HttpContext.Session.GetString("Role");
    protected bool IsAuthenticated => UserId is not null;

    protected IActionResult RedirectToLogin() => RedirectToAction("SignIn", "Auth");

    /// <summary>Sends a signed-in user to the landing page for their role.</summary>
    protected IActionResult RedirectToHome() => Role switch
    {
        "Admin" => RedirectToAction("Index", "Admin"),
        "Marshal" => RedirectToAction("Index", "Marshal"),
        _ => RedirectToAction("Dashboard", "Home")
    };
}
