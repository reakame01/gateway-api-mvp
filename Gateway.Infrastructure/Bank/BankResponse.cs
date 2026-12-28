using System.Text.Json;
using Gateway.Application.Checkout;

namespace Gateway.Infrastructure.Bank;

internal static class BankResponse
{
    public const string DebitsPath = "bank/debits";
    public const string SucceededStatus = "SUCCEEDED";

    // Parse the raw bytes so an unknown charset in the response headers cannot escape as an error.
    public static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return JsonSerializer.Deserialize<T>(bytes, JsonSerializerOptions.Web);
    }

    public static bool IsUnclearOutcome(Exception ex) => ex is HttpRequestException
        or OperationCanceledException
        or JsonException
        or IOException;

    public sealed record DebitBody(string? GatewayReference, string? AccountNo, long Amount, string? Status)
    {
        public bool Matches(BankDebitRequest expected) =>
            GatewayReference == expected.GatewayReference
            && AccountNo == expected.AccountNo
            && Amount == expected.Amount;
    }

    public sealed record ErrorBody(string? Code);
}
