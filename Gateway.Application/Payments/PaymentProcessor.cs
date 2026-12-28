using Gateway.Application.Checkout;
using Gateway.Application.Outbox;
using Gateway.Domain;

namespace Gateway.Application.Payments;

public enum PaymentProcessingResult
{
    Settled,
    InquiryScheduled,
    Skipped,
    Invalid
}

public sealed class PaymentProcessor(
    ICheckoutStore checkoutStore,
    IBankClient bankClient,
    CheckoutFlowSettings settings,
    TimeProvider clock)
{
    public async Task<PaymentProcessingResult> ProcessAsync(string? payload, CancellationToken cancellationToken)
    {
        // An unusable message would fail on every retry, so report it for the consumer to skip.
        var message = PaymentRequestedMessage.TryParse(payload);
        if (message is null)
        {
            return PaymentProcessingResult.Invalid;
        }

        var session = await checkoutStore.GetByIdAsync(message.PaymentId, cancellationToken);
        if (session is null)
        {
            return PaymentProcessingResult.Invalid;
        }

        // Kafka delivers at least once; a settled payment or one awaiting inquiry is already handled.
        if (session.Status != PaymentStatus.PROCESSING || session.NextInquiryAt is not null)
        {
            return PaymentProcessingResult.Skipped;
        }

        if (string.IsNullOrWhiteSpace(session.PayerAccount))
        {
            return PaymentProcessingResult.Invalid;
        }

        // No DB transaction is held while waiting on the bank. The session id is the stable
        // gatewayReference, so a redelivered message replays the same debit instead of charging again.
        var outcome = await bankClient.DebitAsync(
            new BankDebitRequest(session.Id, session.PayerAccount, session.Amount),
            cancellationToken);

        // On shutdown leave the payment untouched so the redelivered message settles it.
        cancellationToken.ThrowIfCancellationRequested();

        var now = clock.GetUtcNow();
        if (outcome == BankDebitOutcome.Unknown)
        {
            session.ScheduleInquiry(now + settings.InquiryDelay);
            return await checkoutStore.TryScheduleInquiryAsync(session, cancellationToken)
                ? PaymentProcessingResult.InquiryScheduled
                : PaymentProcessingResult.Skipped;
        }

        var from = session.Status;
        if (outcome == BankDebitOutcome.Succeeded)
        {
            session.Succeed();
        }
        else
        {
            session.Fail();
        }

        var result = PaymentEvent.Transitioned($"pe_{Guid.NewGuid():N}", session.Id, from, session.Status, now);
        // Guarded by PROCESSING so a concurrent settlement is never overwritten.
        return await checkoutStore.TrySaveResultAsync(session, result, cancellationToken)
            ? PaymentProcessingResult.Settled
            : PaymentProcessingResult.Skipped;
    }
}
