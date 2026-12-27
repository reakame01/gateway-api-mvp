using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gateway.Domain;

namespace Gateway.Application.PaymentSessions;

public sealed class PaymentSessionService(
    IPaymentSessionStore store,
    CheckoutSettings checkoutSettings,
    TimeProvider clock)
{
    public const int SessionLifetimeMinutes = 15;
    public const int MaxMerchantOrderIdLength = 64;
    public const int MaxIdempotencyKeyLength = 128;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task<PaymentSessionResult> CreateAsync(
        CreatePaymentSessionCommand command,
        CancellationToken cancellationToken = default)
    {
        ValidateCreate(command);

        var requestHash = HashRequest(command);
        if (!string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            var existing = await store.GetIdempotencyKeyAsync(
                command.MerchantId,
                command.IdempotencyKey,
                cancellationToken);
            if (existing is not null)
            {
                return ReplayOrConflict(existing, requestHash);
            }
        }

        var now = clock.GetUtcNow();
        var session = PaymentSession.Create(
            id: $"ps_{Guid.NewGuid():N}",
            merchantId: command.MerchantId,
            merchantOrderId: command.MerchantOrderId!,
            amount: command.Amount!.Value,
            currency: command.Currency!,
            checkoutToken: CreateCheckoutToken(),
            returnUrl: command.ReturnUrl!,
            expiresAt: now.AddMinutes(SessionLifetimeMinutes),
            createdAt: now);

        var createdEvent = PaymentEvent.Created($"pe_{Guid.NewGuid():N}", session.Id, now);
        var result = ToCreateResult(session);
        IdempotencyKey? idempotency = null;
        if (!string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            idempotency = new IdempotencyKey
            {
                MerchantId = command.MerchantId,
                Key = command.IdempotencyKey,
                RequestHash = requestHash,
                ResponseStatus = result.StatusCode,
                ResponseBody = result.Body,
                PaymentSessionId = session.Id,
                CreatedAt = now
            };
        }

        try
        {
            // Session, create event, and idempotency row must commit together so a retry cannot see a half-written create.
            await store.AddCreatedAsync(session, createdEvent, idempotency, cancellationToken);
            return result;
        }
        catch (IdempotencyConflictException)
        {
            var winner = await store.GetIdempotencyKeyAsync(
                command.MerchantId,
                command.IdempotencyKey!,
                cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return ReplayOrConflict(winner, requestHash);
        }
    }

    public async Task<PaymentSessionResult> GetAsync(
        string merchantId,
        string paymentSessionId,
        CancellationToken cancellationToken = default)
    {
        var session = await LoadOwnedSessionAsync(merchantId, paymentSessionId, cancellationToken);
        session = await ExpireIfNeededAsync(merchantId, session, cancellationToken);
        return ToDetailResult(session);
    }

    public async Task<PaymentSessionResult> CancelAsync(
        string merchantId,
        string paymentSessionId,
        CancellationToken cancellationToken = default)
    {
        var session = await LoadOwnedSessionAsync(merchantId, paymentSessionId, cancellationToken);
        session = await ExpireIfNeededAsync(merchantId, session, cancellationToken);

        if (session.Status != PaymentStatus.CREATED)
        {
            throw new PaymentSessionException(
                409,
                PaymentSessionErrorCodes.PaymentSessionNotCancellable,
                "Only a CREATED payment session can be cancelled.");
        }

        try
        {
            var from = session.Status;
            var now = clock.GetUtcNow();
            session.Cancel();
            var paymentEvent = PaymentEvent.Transitioned(
                $"pe_{Guid.NewGuid():N}",
                session.Id,
                from,
                session.Status,
                now);
            // Persist only if the row is still CREATED and unexpired, so two cancels cannot both win.
            var cancelled = await store.TrySaveStatusChangeAsync(
                session.Id,
                from,
                session.Status,
                now,
                paymentEvent,
                cancellationToken);
            if (!cancelled)
            {
                throw new PaymentSessionException(
                    409,
                    PaymentSessionErrorCodes.PaymentSessionNotCancellable,
                    "Only a CREATED payment session can be cancelled.");
            }

            return ToDetailResult(session);
        }
        catch (InvalidPaymentTransitionException ex)
        {
            throw new PaymentSessionException(409, ex.ErrorCode, ex.Message);
        }
    }

    private async Task<PaymentSession> LoadOwnedSessionAsync(
        string merchantId,
        string paymentSessionId,
        CancellationToken cancellationToken)
    {
        var session = await store.GetByIdAsync(paymentSessionId, cancellationToken);
        if (session is null || session.MerchantId != merchantId)
        {
            throw new PaymentSessionException(
                404,
                PaymentSessionErrorCodes.PaymentSessionNotFound,
                "Payment session was not found.");
        }

        return session;
    }

    private async Task<PaymentSession> ExpireIfNeededAsync(
        string merchantId,
        PaymentSession session,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (session.Status != PaymentStatus.CREATED || session.ExpiresAt > now)
        {
            return session;
        }

        try
        {
            var from = session.Status;
            session.Expire();
            var paymentEvent = PaymentEvent.Transitioned(
                $"pe_{Guid.NewGuid():N}",
                session.Id,
                from,
                session.Status,
                now);
            // Write EXPIRED only while the row is still CREATED, so concurrent readers share one event.
            var expired = await store.TrySaveStatusChangeAsync(
                session.Id,
                from,
                session.Status,
                now,
                paymentEvent,
                cancellationToken);
            if (expired)
            {
                return session;
            }

            return await LoadOwnedSessionAsync(merchantId, session.Id, cancellationToken);
        }
        catch (InvalidPaymentTransitionException ex)
        {
            throw new PaymentSessionException(409, ex.ErrorCode, ex.Message);
        }
    }

    private static void ValidateCreate(CreatePaymentSessionCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.IdempotencyKey) || command.IdempotencyKey.Length > MaxIdempotencyKeyLength)
        {
            throw new PaymentSessionException(
                400,
                PaymentSessionErrorCodes.IdempotencyKeyRequired,
                "Idempotency-Key is required.");
        }

        if (command.AmountWasNonInteger || command.Amount is null or <= 0)
        {
            throw new PaymentSessionException(
                400,
                PaymentSessionErrorCodes.InvalidAmount,
                "amount must be a positive integer in satang.");
        }

        if (!string.Equals(command.Currency, "THB", StringComparison.Ordinal))
        {
            throw new PaymentSessionException(
                400,
                PaymentSessionErrorCodes.InvalidCurrency,
                "currency must be THB.");
        }

        if (string.IsNullOrWhiteSpace(command.MerchantOrderId) || command.MerchantOrderId.Length > MaxMerchantOrderIdLength)
        {
            throw new PaymentSessionException(
                400,
                PaymentSessionErrorCodes.InvalidMerchantOrderId,
                "merchantOrderId is required and must be at most 64 characters.");
        }

        if (!Uri.TryCreate(command.ReturnUrl, UriKind.Absolute, out var returnUrl)
            || (returnUrl.Scheme != Uri.UriSchemeHttp && returnUrl.Scheme != Uri.UriSchemeHttps))
        {
            throw new PaymentSessionException(
                400,
                PaymentSessionErrorCodes.InvalidReturnUrl,
                "returnUrl must be an absolute http or https URL.");
        }
    }

    private static string HashRequest(CreatePaymentSessionCommand command)
    {
        var canonical = JsonSerializer.Serialize(
            new
            {
                merchantOrderId = command.MerchantOrderId,
                amount = command.Amount,
                currency = command.Currency,
                returnUrl = command.ReturnUrl
            },
            JsonOptions);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static PaymentSessionResult ReplayOrConflict(IdempotencyKey existing, string requestHash)
    {
        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
        {
            throw new PaymentSessionException(
                409,
                PaymentSessionErrorCodes.IdempotencyKeyReused,
                "Idempotency-Key was already used with a different request body.");
        }

        using var document = JsonDocument.Parse(existing.ResponseBody);
        var root = document.RootElement;
        return new PaymentSessionResult(
            existing.ResponseStatus,
            existing.ResponseBody,
            root.GetProperty("id").GetString()!,
            root.GetProperty("status").GetString()!,
            root.GetProperty("checkoutUrl").GetString()!,
            root.GetProperty("expiresAt").GetDateTimeOffset(),
            string.Empty,
            0,
            string.Empty,
            string.Empty);
    }

    private PaymentSessionResult ToCreateResult(PaymentSession session)
    {
        var checkoutUrl = checkoutSettings.BuildCheckoutUrl(session.CheckoutToken);
        var body = JsonSerializer.Serialize(
            new
            {
                id = session.Id,
                status = session.Status.ToString(),
                checkoutUrl,
                expiresAt = session.ExpiresAt
            },
            JsonOptions);

        return new PaymentSessionResult(
            201,
            body,
            session.Id,
            session.Status.ToString(),
            checkoutUrl,
            session.ExpiresAt,
            session.MerchantOrderId,
            session.Amount,
            session.Currency,
            session.ReturnUrl);
    }

    private PaymentSessionResult ToDetailResult(PaymentSession session)
    {
        var checkoutUrl = checkoutSettings.BuildCheckoutUrl(session.CheckoutToken);
        var body = JsonSerializer.Serialize(
            new
            {
                id = session.Id,
                status = session.Status.ToString(),
                merchantOrderId = session.MerchantOrderId,
                amount = session.Amount,
                currency = session.Currency,
                returnUrl = session.ReturnUrl,
                checkoutUrl,
                expiresAt = session.ExpiresAt
            },
            JsonOptions);

        return new PaymentSessionResult(
            200,
            body,
            session.Id,
            session.Status.ToString(),
            checkoutUrl,
            session.ExpiresAt,
            session.MerchantOrderId,
            session.Amount,
            session.Currency,
            session.ReturnUrl);
    }

    private static string CreateCheckoutToken()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    }
}

public sealed class IdempotencyConflictException : Exception
{
}
