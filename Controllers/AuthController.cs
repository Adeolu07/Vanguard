using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Tripfinity.Interfaces;
using Tripfinity.Models.Data;
using Tripfinity.Models.ViewModels;
using Tripfinity.Utilities;

namespace Tripfinity.Controllers;

public class AuthController(IAuthService auth, IUserSession session) : ParentController
{
    [HttpGet] public IActionResult DecisionLogin() => GuestView();
    [HttpGet] public IActionResult DecisionSignUp() => GuestView();
    [HttpGet] public IActionResult SignIn() => GuestView();
    [HttpGet] public IActionResult MarshalSignIn() => GuestView();
    [HttpGet] public IActionResult SignUp() => GuestView();
    [HttpGet] public IActionResult MarshalSignUp() => GuestView();
    [HttpGet] public IActionResult ForgotPassword() => View();
    [HttpGet] public IActionResult ResendConfirmation() => View();
    [HttpGet] public IActionResult PassengerConfirmation() => View("CheckEmail", "SignIn");
    [HttpGet] public IActionResult MarshalConfirmation() => View("CheckEmail", "MarshalSignIn");

    [HttpPost, EnableRateLimiting(RateLimitPolicies.Authentication)]
    public Task<IActionResult> SignIn(LoginViewModel model) => SignInAsync(model);

    [HttpPost, EnableRateLimiting(RateLimitPolicies.Authentication)]
    public Task<IActionResult> MarshalSignIn(LoginViewModel model) => SignInAsync(model, requiredRole: "Marshal");

    [HttpPost, EnableRateLimiting(RateLimitPolicies.Authentication)]
    public async Task<IActionResult> SignUp(RegisterViewModel model) =>
        !ModelState.IsValid
            ? View(model)
            : After(await auth.SignUpAsync(model), nameof(PassengerConfirmation), model);

    [HttpPost, EnableRateLimiting(RateLimitPolicies.Authentication)]
    public async Task<IActionResult> MarshalSignUp(MarshalRegisterViewModel model) =>
        !ModelState.IsValid
            ? View(model)
            : After(await auth.RegisterMarshalAsync(model), nameof(MarshalConfirmation), model);

    [HttpGet]
    public async Task<IActionResult> ConfirmEmail(int userId, string? token)
    {
        if (await auth.ConfirmEmailAsync(userId, token))
        {
            TempData["Success"] = "Your email is confirmed. You can sign in now.";
            return RedirectToAction(nameof(SignIn));
        }

        TempData["Error"] = "That confirmation link is invalid or has expired. Ask for a new one below.";
        return RedirectToAction(nameof(ResendConfirmation));
    }

    [HttpPost, EnableRateLimiting(RateLimitPolicies.Authentication)]
    public async Task<IActionResult> ResendConfirmation(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            ModelState.AddModelError("", "Email is required.");
            return View();
        }

        TempData["Success"] = (await auth.ResendConfirmationAsync(email.Trim())).Message;
        return RedirectToAction(nameof(ResendConfirmation));
    }

    [HttpPost, EnableRateLimiting(RateLimitPolicies.Authentication)]
    public async Task<IActionResult> ForgotPassword(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            ModelState.AddModelError("", "Email is required.");
            return View();
        }

        TempData["Success"] = (await auth.ForgotPasswordAsync(email.Trim())).Message;
        return RedirectToAction(nameof(ForgotPassword));
    }

    [HttpGet]
    public IActionResult ResetPassword(string? email, string? token) =>
        string.IsNullOrEmpty(email) || string.IsNullOrEmpty(token)
            ? RedirectToAction(nameof(ForgotPassword))
            : View(new ResetPasswordViewModel { Email = email, Token = token });

    [HttpPost, EnableRateLimiting(RateLimitPolicies.Authentication)]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var result = await auth.ResetPasswordAsync(model.Email, model.Token, model.NewPassword);
        if (result.Success) TempData["Success"] = result.Message;
        return After(result, nameof(SignIn), model);
    }

    [HttpPost]
    public IActionResult Logout()
    {
        session.End();
        return RedirectToAction("Index", "Home");
    }

    private async Task<IActionResult> SignInAsync(LoginViewModel model, string? requiredRole = null)
    {
        if (!ModelState.IsValid) return View(model);

        var result = await auth.SignInAsync(model.Email, model.Password);
        if (result.User is not { } user) return Rejected(result.Message, model);

        if (requiredRole is not null && user.Role != requiredRole)
            return Rejected("These credentials do not have marshal access.", model);

        await session.StartAsync(user);
        return RedirectToHome();
    }

    private IActionResult GuestView() => IsAuthenticated ? RedirectToHome() : View();

    private IActionResult After(AuthResponse result, string nextAction, object model) =>
        result.Success ? RedirectToAction(nextAction) : Rejected(result.Message, model);

    private IActionResult Rejected(string message, object model)
    {
        ModelState.AddModelError("", message);
        return View(model);
    }
}
