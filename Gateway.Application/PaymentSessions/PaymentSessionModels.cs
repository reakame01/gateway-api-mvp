namespace Gateway.Application.PaymentSessions;

public sealed record CreatePaymentSessionCommand(
    string MerchantId,
    string? IdempotencyKey,
    string? MerchantOrderId,
    long? Amount,
    bool AmountWasNonInteger,
    string? Currency,
    string? ReturnUrl);

public sealed record PaymentSessionResult(
    int StatusCode,
    string Body,
    string Id,
    string Status,
    string CheckoutUrl,
    DateTimeOffset ExpiresAt,
    string MerchantOrderId,
    long Amount,
    string Currency,
    string ReturnUrl);

public sealed class CheckoutSettings
{
    public CheckoutSettings(string publicBaseUrl)
    {
        PublicBaseUrl = publicBaseUrl.TrimEnd('/');
    }

    public string PublicBaseUrl { get; }

    public string BuildCheckoutUrl(string checkoutToken) => $"{PublicBaseUrl}/checkout/{checkoutToken}";
}
