using System.Text.Json;

namespace MockBank.Api.Contracts;

public sealed class DebitRequest
{
    public string? GatewayReference { get; set; }

    public string? AccountNo { get; set; }

    public JsonElement Amount { get; set; }
}

public sealed record ErrorResponse(string Code, string Message);

public sealed record DebitResponse(
    string Id,
    string GatewayReference,
    string AccountNo,
    long Amount,
    string Status,
    DateTimeOffset CreatedAt);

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
