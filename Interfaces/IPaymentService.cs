using Tripfinity.Models.Tables;

namespace Tripfinity.Interfaces;

public interface IPaymentService
{
    Task<PaymentResult> ProcessPaymentAsync(User user, Booking booking);
    Task<PaymentResult> ProcessCancellationAsync(Booking booking, User user, bool isMarshal, DateTime tripTime);
}

public class PaymentResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public string? TransactionId { get; set; }
    public string? TraceId { get; set; }
    public bool Refunded { get; set; }

    /// <summary>The refund was sent but not confirmed, so a person has to check it.</summary>
    public bool NeedsReview { get; set; }
}