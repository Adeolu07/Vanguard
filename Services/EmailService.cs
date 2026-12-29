using System.Net;
using Resend;
using Tripfinity.Interfaces;

namespace Tripfinity.Services;

public class EmailService(IConfiguration config, ILogger<EmailService> logger) : IEmailService
{
    public Task SendConfirmationEmailAsync(string email, string confirmationLink) =>
        SendEmailAsync(email, "Confirm your email on Tripfinity", Template(
            "Welcome to Tripfinity",
            "Confirm your email address to activate your account. This link is valid for 24 hours.",
            "Confirm my email", confirmationLink,
            "If you didn't create an account, you can ignore this email."));

    public Task SendPasswordResetEmailAsync(string email, string resetLink) =>
        SendEmailAsync(email, "Reset your Tripfinity password", Template(
            "Forgot your password?",
            "Use the button below to choose a new one. This link is valid for 1 hour.",
            "Reset my password", resetLink,
            "If you didn't request this, you can ignore this email."));

    public async Task SendEmailAsync(string email, string subject, string htmlMessage)
    {
        var apiKey = config["Resend:apiKey"];
        var fromEmail = config["Resend:fromEmail"];

        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(fromEmail))
        {
            logger.LogError("Email delivery is not configured (missing Resend:apiKey or Resend:fromEmail)");
            return;
        }

        try
        {
            var response = await ResendClient.Create(apiKey).EmailSendAsync(new EmailMessage
            {
                From = fromEmail,
                To = email,
                Subject = subject,
                HtmlBody = htmlMessage
            });

            if (response.Success) logger.LogInformation("Email sent: {Subject}", subject);
            else logger.LogError("Email delivery failed for message {Subject}", subject);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Email delivery failed for message {Subject}", subject);
        }
    }

    // Inline styles only: several mail clients strip <style> blocks.
    public static string Template(string heading, string body, string action, string link, string footnote) =>
        $"""
         <!DOCTYPE html>
         <html lang="en">
         <body style="margin:0;padding:32px 16px;background:#f3f5f1;font-family:'Segoe UI',Arial,sans-serif;color:#14231c;">
           <div style="max-width:480px;margin:0 auto;background:#ffffff;border:1px solid #dde3da;border-radius:12px;padding:32px;">
             <p style="margin:0 0 24px;font-size:18px;font-weight:700;color:#0b5d3b;">Tripfinity</p>
             <h1 style="margin:0 0 12px;font-size:22px;">{heading}</h1>
             <p style="margin:0 0 24px;font-size:15px;line-height:1.6;color:#4c5b53;">{body}</p>
             <a href="{WebUtility.HtmlEncode(link)}" style="display:inline-block;background:#0b5d3b;color:#ffffff;padding:13px 26px;border-radius:8px;text-decoration:none;font-weight:600;">{action}</a>
             <p style="margin:28px 0 0;font-size:13px;color:#6b7a72;">{footnote}</p>
           </div>
         </body>
         </html>
         """;
}
