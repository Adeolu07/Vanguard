using Tripfinity.Models.Data;
using Tripfinity.Models.ViewModels;

namespace Tripfinity.Interfaces;

/// <summary>
/// Account rules only: who may register, sign in, confirm an address or reset a
/// password. Sessions, emails, wallets and bank checks live behind their own interfaces.
/// </summary>
public interface IAuthService
{
    Task<AuthResponse> SignUpAsync(RegisterViewModel model);
    Task<AuthResponse> RegisterMarshalAsync(MarshalRegisterViewModel model);
    Task<AuthResponse> SignInAsync(string email, string password);
    Task<bool> ConfirmEmailAsync(int userId, string? token);
    Task<AuthResponse> ResendConfirmationAsync(string email);
    Task<AuthResponse> ForgotPasswordAsync(string email);
    Task<AuthResponse> ResetPasswordAsync(string email, string token, string newPassword);
}
