using Tripfinity.Interfaces;
using Tripfinity.Models.Tables;
using Tripfinity.Utilities;

namespace Tripfinity.Services;

public class AccountNotifier(
    IEmailService email,
    LinkGenerator links,
    IHttpContextAccessor accessor,
    IConfiguration configuration) : IAccountNotifier
{
    public Task SendConfirmationAsync(User user) =>
        email.SendConfirmationEmailAsync(user.Email,
            Link("ConfirmEmail", new { userId = user.Id, token = user.EmailConfirmationToken }));

    public Task SendPasswordResetAsync(User user) =>
        email.SendPasswordResetEmailAsync(user.Email,
            Link("ResetPassword", new { email = user.Email, token = user.PasswordResetToken }));

    private string Link(string action, object values) =>
        PublicUrl.Build(accessor.HttpContext!, configuration, links.GetPathByAction(action, "Auth", values)!);
}
