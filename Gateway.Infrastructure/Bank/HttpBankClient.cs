using System.Net;
using System.Net.Http.Json;
using Gateway.Application.Checkout;
using static Gateway.Infrastructure.Bank.BankResponse;

namespace Gateway.Infrastructure.Bank;

public sealed class HttpBankClient(HttpClient httpClient) : IBankClient
{
    private const string InsufficientFunds = "INSUFFICIENT_FUNDS";
    private const string AccountSuspended = "ACCOUNT_SUSPENDED";
    private const string AccountNotFound = "ACCOUNT_NOT_FOUND";

    public async Task<BankDebitOutcome> DebitAsync(BankDebitRequest request, CancellationToken cancellationToken)
    {
        if (httpClient.BaseAddress is null)
        {
            return BankDebitOutcome.Unknown;
        }

        try
        {
            // Send the debit once. A retry after a timeout could hide whether money moved,
            // so an unclear outcome is left for the inquiry flow instead.
            using var response = await httpClient.PostAsJsonAsync(DebitsPath, request, cancellationToken);
            return await MapAsync(request, response, cancellationToken);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown must not be recorded as an unknown outcome; the message is redelivered later.
            throw new OperationCanceledException("The bank debit was cancelled.", ex, cancellationToken);
        }
        catch (Exception ex) when (IsUnclearOutcome(ex))
        {
            // The bank may already have debited, so never report these as a rejection.
            return BankDebitOutcome.Unknown;
        }
    }

    private static async Task<BankDebitOutcome> MapAsync(
        BankDebitRequest request,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                var debit = await ReadAsync<DebitBody>(response, cancellationToken);
                return debit is not null
                    && debit.Status == SucceededStatus
                    && debit.Matches(request)
                    ? BankDebitOutcome.Succeeded
                    : BankDebitOutcome.Unknown;

            case HttpStatusCode.UnprocessableEntity:
                var rejected = await ReadAsync<ErrorBody>(response, cancellationToken);
                return rejected?.Code is InsufficientFunds or AccountSuspended
                    ? BankDebitOutcome.Rejected
                    : BankDebitOutcome.Unknown;

            case HttpStatusCode.NotFound:
                var missing = await ReadAsync<ErrorBody>(response, cancellationToken);
                return missing?.Code == AccountNotFound
                    ? BankDebitOutcome.Rejected
                    : BankDebitOutcome.Unknown;

            default:
                return BankDebitOutcome.Unknown;
        }
    }
}
