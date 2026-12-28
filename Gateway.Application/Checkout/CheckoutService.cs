using Gateway.Application.Outbox;
using Gateway.Application.PaymentSessions;
using Gateway.Domain;

namespace Gateway.Application.Checkout;

public sealed class CheckoutService(
    ICheckoutStore checkoutStore,
    IPaymentSessionStore sessionStore,
    CheckoutFlowSettings settings,
    TimeProvider clock)
{
    public const string SimulatedOtp = "123456";
    public const int MaxAccountNoLength = 32;

    public async Task<CheckoutView> ConfirmAsync(
        string token,
        ConfirmCheckoutCommand command,
        CancellationToken cancellationToken = default)
    {
        var session = await LoadAsync(token, cancellationToken);
        if (session.Status != PaymentStatus.CREATED)
        {
            throw NotConfirmable();
        }

        var accountNo = command.AccountNo;
        if (string.IsNullOrWhiteSpace(accountNo)
            || accountNo.Length > MaxAccountNoLength
            || !settings.TestAccounts.Contains(accountNo, StringComparer.Ordinal))
        {
            throw new PaymentSessionException(400, CheckoutErrorCodes.InvalidAccountNo, "accountNo is invalid.");
        }

        if (!string.Equals(command.Otp, SimulatedOtp, StringComparison.Ordinal))
        {
            throw new PaymentSessionException(400, CheckoutErrorCodes.InvalidOtp, "OTP is invalid.");
        }

        var merchantName = await checkoutStore.GetMerchantNameAsync(session.MerchantId, cancellationToken);

        var now = clock.GetUtcNow();
        var started = Transition(session, () => session.StartProcessing(accountNo), now);
        var requested = PaymentRequestedMessage.CreateOutbox(session.Id, now);
        // The conditional update picks a single winner, so only one payment.requested is written.
        if (!await checkoutStore.TryStartProcessingAsync(session, now, started, requested, cancellationToken))
        {
            // The session may have expired between the read and the update; record that before rejecting.
            await LoadAsync(token, cancellationToken);
            throw NotConfirmable();
        }

        // The committed outbox message hands the debit to the Payment Worker.
        return ToView(session, merchantName);
    }

    private static PaymentSessionException NotFound()
    {
        return new PaymentSessionException(404, CheckoutErrorCodes.CheckoutNotFound, "Checkout was not found.");
    }

    private static PaymentSessionException NotConfirmable()
    {
        return new PaymentSessionException(
            409,
            CheckoutErrorCodes.CheckoutNotConfirmable,
            "Only a CREATED checkout can be confirmed.");
    }

    public async Task<CheckoutView> GetAsync(string token, CancellationToken cancellationToken = default)
    {
        var session = await LoadAsync(token, cancellationToken);
        var merchantName = await checkoutStore.GetMerchantNameAsync(session.MerchantId, cancellationToken);
        return ToView(session, merchantName);
    }

    private async Task<PaymentSession> LoadAsync(string token, CancellationToken cancellationToken)
    {
        var session = await checkoutStore.GetByTokenAsync(token, cancellationToken)
            ?? throw NotFound();

        var now = clock.GetUtcNow();
        if (session.Status != PaymentStatus.CREATED || session.ExpiresAt > now)
        {
            return session;
        }

        var paymentEvent = Transition(session, session.Expire, now);
        // Write EXPIRED only while the row is still CREATED, so concurrent readers share one event.
        var expired = await sessionStore.TrySaveStatusChangeAsync(
            session.Id,
            PaymentStatus.CREATED,
            session.Status,
            now,
            paymentEvent,
            cancellationToken);

        return expired ? session : await ReloadAsync(session.Id, cancellationToken);
    }

    private async Task<PaymentSession> ReloadAsync(string sessionId, CancellationToken cancellationToken)
    {
        return await sessionStore.GetByIdAsync(sessionId, cancellationToken)
            ?? throw NotFound();
    }

    private static PaymentEvent Transition(PaymentSession session, Action change, DateTimeOffset now)
    {
        var from = session.Status;
        try
        {
            change();
        }
        catch (InvalidPaymentTransitionException ex)
        {
            throw new PaymentSessionException(409, ex.ErrorCode, ex.Message);
        }

        return PaymentEvent.Transitioned($"pe_{Guid.NewGuid():N}", session.Id, from, session.Status, now);
    }

    private CheckoutView ToView(PaymentSession session, string merchantName)
    {
        return new CheckoutView(
            merchantName,
            session.Amount,
            session.Currency,
            session.Status.ToString(),
            session.ExpiresAt,
            session.ReturnUrl,
            settings.TestAccounts);
    }
}
