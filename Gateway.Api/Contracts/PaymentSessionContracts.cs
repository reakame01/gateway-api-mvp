using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gateway.Api.Contracts;

public sealed class CreatePaymentSessionRequest
{
    public string? MerchantOrderId { get; set; }

    public JsonElement Amount { get; set; }

    public string? Currency { get; set; }

    public string? ReturnUrl { get; set; }

    public string? WebhookUrl { get; set; }
}

public sealed record ErrorResponse(string Code, string Message);

public sealed record CreatePaymentSessionResponse(
    string Id,
    string Status,
    string CheckoutUrl,
    DateTimeOffset ExpiresAt);

public sealed record PaymentSessionResponse(
    string Id,
    string Status,
    string MerchantOrderId,
    long Amount,
    string Currency,
    string ReturnUrl,
    string CheckoutUrl,
    DateTimeOffset ExpiresAt);

public static class AmountParser
{
    public static (long? Amount, bool NonInteger) Parse(JsonElement amount)
    {
        if (amount.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return (null, false);
        }

        if (amount.ValueKind != JsonValueKind.Number)
        {
            return (null, true);
        }

        if (amount.TryGetInt64(out var integer))
        {
            return (integer, false);
        }

        return (null, true);
    }
}
