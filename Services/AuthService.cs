using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Tripfinity.Interfaces;
using Tripfinity.Models.Data;
using Tripfinity.Models.Enums;
using Tripfinity.Models.Tables;
using Tripfinity.Models.ViewModels;
using Tripfinity.Utilities;

namespace Tripfinity.Services;

public class AuthService(
    AppDbContext db,
    IPasswordHasher<User> hasher,
    IAccountNotifier notifier,
    IWalletProvisioner wallets,
    IPayoutAccountVerifier payouts,
    ILogger<AuthService> logger) : IAuthService
{
    private const string BadCredentials = "Invalid email or password.";

    // Verified against when the address is unknown, so that path costs the same as a wrong password.
    private static readonly string DecoyHash = new PasswordHasher<User>().HashPassword(null!, NewToken());

    public Task<AuthResponse> SignUpAsync(RegisterViewModel model) =>
        RegisterAsync(new User
        {
            Email = model.Email,
            FirstName = model.FirstName,
            LastName = model.LastName,
            PhoneNumber = model.PhoneNumber,
            Role = "Passenger"
        }, model.Password);

    public async Task<AuthResponse> RegisterMarshalAsync(MarshalRegisterViewModel model)
    {
        if (!Enum.TryParse<TransportType>(model.VehicleType, out var vehicle) || !Enum.IsDefined(vehicle))
            return Fail("Select a valid vehicle type.");

        var marshal = new User
        {
            Email = model.Email,
            FirstName = model.FirstName,
            LastName = model.LastName,
            PhoneNumber = model.PhoneNumber,
            Role = "Marshal",
            VehicleType = vehicle.ToString(),
            LicenseId = model.LicenseId,
            VehicleId = $"VEH-{vehicle.ToString()[..3].ToUpperInvariant()}-{NewToken()[..8].ToUpperInvariant()}"
        };

        var accountNumber = model.AccountNumber?.Trim() ?? "";
        var bankCode = model.BankCode ?? "";

        if (accountNumber == "" && bankCode == "")
            return await RegisterAsync(marshal, model.Password);

        if (accountNumber == "" || bankCode == "")
            return Fail("Provide both account number and bank, or leave both blank.");

        var check = await payouts.VerifyAsync(accountNumber, bankCode, model.FirstName, model.LastName);
        if (!check.Success) return Fail(check.Message);

        return await RegisterAsync(marshal, model.Password, new MarshalBankAccount
        {
            Marshal = marshal,
            FirstName = model.FirstName,
            LastName = model.LastName,
            AccountNumber = accountNumber,
            BankCode = bankCode,
            BankName = Banks.GetBankName(bankCode)!,
            AccountName = check.Message,
            CreatedAt = DateTime.UtcNow
        });
    }

    public async Task<AuthResponse> SignInAsync(string email, string password)
    {
        var user = await FindAsync(email);
        var verdict = hasher.VerifyHashedPassword(user!, user?.PasswordHash ?? DecoyHash, password);

        if (user is null || verdict == PasswordVerificationResult.Failed)
        {
            logger.LogWarning("Sign-in failed: invalid credentials");
            return Fail(BadCredentials);
        }

        if (!user.IsEmailConfirmed) return Fail("Please confirm your email address before signing in.");
        if (!user.IsActive) return Fail(BadCredentials);

        if (verdict == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = hasher.HashPassword(user, password);
            await db.SaveChangesAsync();
        }

        logger.LogInformation("User {UserId} signed in", user.Id);
        return Ok("Sign in successful", user);
    }

    public async Task<bool> ConfirmEmailAsync(int userId, string? token)
    {
        var user = await db.Users.FindAsync(userId);
        if (user is null) return false;
        if (user.IsEmailConfirmed) return true;
        if (!IsLive(user.EmailConfirmationToken, user.ConfirmationTokenExpiry, token)) return false;

        // A wallet outage must not cost the user their account: the wallet page can retry later.
        await wallets.EnsureWalletAsync(user);

        user.IsEmailConfirmed = user.IsActive = true;
        user.EmailConfirmationToken = null;
        user.ConfirmationTokenExpiry = null;
        await db.SaveChangesAsync();
        return true;
    }

    public async Task<AuthResponse> ResendConfirmationAsync(string email)
    {
        // At most one a minute per account, so the form cannot be used to flood an inbox.
        if (await FindAsync(email) is { IsEmailConfirmed: false } user
            && !(user.EmailConfirmationSentAt > DateTime.UtcNow.AddMinutes(-1)))
        {
            // A link that still works is sent again, so either email will do.
            if (string.IsNullOrEmpty(user.EmailConfirmationToken) || !(user.ConfirmationTokenExpiry > DateTime.UtcNow))
                user.EmailConfirmationToken = NewToken();
            user.ConfirmationTokenExpiry = DateTime.UtcNow.AddDays(1);
            user.EmailConfirmationSentAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            await notifier.SendConfirmationAsync(user);
        }

        // Same answer either way, so the form cannot be used to discover accounts.
        return Ok("If that account is waiting to be confirmed, a new link is on its way. Allow a minute before asking again.");
    }

    public async Task<AuthResponse> ForgotPasswordAsync(string email)
    {
        if (await FindAsync(email) is { } user)
        {
            user.PasswordResetToken = NewToken();
            user.PasswordResetTokenExpiry = DateTime.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
            await notifier.SendPasswordResetAsync(user);
        }

        // Same answer either way, so the form cannot be used to discover accounts.
        return Ok("If an account exists for that address, a reset link has been sent.");
    }

    public async Task<AuthResponse> ResetPasswordAsync(string email, string token, string newPassword)
    {
        var user = await FindAsync(email);
        if (user is null || !IsLive(user.PasswordResetToken, user.PasswordResetTokenExpiry, token))
            return Fail("Invalid or expired reset link.");

        user.PasswordHash = hasher.HashPassword(user, newPassword);
        user.PasswordResetToken = null;
        user.PasswordResetTokenExpiry = null;
        await db.SaveChangesAsync();

        logger.LogInformation("Password reset for user {UserId}", user.Id);
        return Ok("Password has been reset. You can sign in now.");
    }

    private async Task<AuthResponse> RegisterAsync(User user, string password, MarshalBankAccount? payout = null)
    {
        if (await FindAsync(user.Email) is null)
        {
            user.CreatedAt = DateTime.UtcNow;
            user.PasswordHash = hasher.HashPassword(user, password);
            user.EmailConfirmationToken = NewToken();
            user.ConfirmationTokenExpiry = DateTime.UtcNow.AddDays(1);
            user.EmailConfirmationSentAt = DateTime.UtcNow;

            db.Users.Add(user);
            if (payout is not null) db.MarshalBankAccounts.Add(payout);
            await db.SaveChangesAsync();

            logger.LogInformation("{Role} account created: {UserId}", user.Role, user.Id);
            await notifier.SendConfirmationAsync(user);
        }

        // Same answer for a taken address, so the form cannot be used to discover accounts.
        return Ok("Account created. Please confirm your email.");
    }

    private Task<User?> FindAsync(string email) => db.Users.FirstOrDefaultAsync(u => u.Email == email);

    private static bool IsLive(string? expected, DateTime? expiry, string? provided) =>
        !string.IsNullOrEmpty(expected) && !string.IsNullOrEmpty(provided) && expiry > DateTime.UtcNow
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(provided));

    private static string NewToken() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    private static AuthResponse Ok(string message, User? user = null) =>
        new() { Success = true, Message = message, User = user };

    private static AuthResponse Fail(string message) => new() { Success = false, Message = message };
}
