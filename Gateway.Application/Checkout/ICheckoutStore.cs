using Gateway.Domain;

namespace Gateway.Application.Checkout;

public interface ICheckoutStore
{
    Task<PaymentSession?> GetByTokenAsync(string checkoutToken, CancellationToken cancellationToken);

    Task<PaymentSession?> GetByIdAsync(string sessionId, CancellationToken cancellationToken);

    Task<string> GetMerchantNameAsync(string merchantId, CancellationToken cancellationToken);

    Task<bool> TryStartProcessingAsync(
        PaymentSession session,
        DateTimeOffset now,
        PaymentEvent paymentEvent,
        OutboxMessage outboxMessage,
        CancellationToken cancellationToken);

    Task<bool> TrySaveResultAsync(
        PaymentSession session,
        PaymentEvent paymentEvent,
        CancellationToken cancellationToken);

    Task<bool> TryScheduleInquiryAsync(PaymentSession session, CancellationToken cancellationToken);
}
