using System.Net;
using Gateway.Application.Checkout;
using Gateway.Application.Inquiry;
using static Gateway.Infrastructure.Bank.BankResponse;

namespace Gateway.Infrastructure.Bank;

public sealed class HttpBankInquiryClient(HttpClient httpClient) : IBankInquiryClient
{
    private const string FailedStatus = "FAILED";
    private const string BankDebitNotFound = "BANK_DEBIT_NOT_FOUND";

    public async Task<BankInquiryOutcome> InquireAsync(BankDebitRequest expected, CancellationToken cancellationToken)
    {
        if (httpClient.BaseAddress is null)
        {
            return BankInquiryOutcome.Unknown;
        }

        try
        {
            var path = $"{DebitsPath}/{Uri.EscapeDataString(expected.GatewayReference)}";
            using var response = await httpClient.GetAsync(path, cancellationToken);
            return await MapAsync(expected, response, cancellationToken);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown must not be recorded as an unknown outcome; the session is inquired again later.
            throw new OperationCanceledException("The bank inquiry was cancelled.", ex, cancellationToken);
        }
        catch (Exception ex) when (IsUnclearOutcome(ex))
        {
            return BankInquiryOutcome.Unknown;
        }
    }

    private static async Task<BankInquiryOutcome> MapAsync(
        BankDebitRequest expected,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                var debit = await ReadAsync<DebitBody>(response, cancellationToken);
                if (debit is null || !debit.Matches(expected))
                {
                    return BankInquiryOutcome.Unknown;
                }

                return debit.Status switch
                {
                    SucceededStatus => BankInquiryOutcome.Succeeded,
                    FailedStatus => BankInquiryOutcome.Failed,
                    _ => BankInquiryOutcome.Unknown
                };

            case HttpStatusCode.NotFound:
                // Only the bank's own not-found code proves there is no debit; a missing route does not.
                var missing = await ReadAsync<ErrorBody>(response, cancellationToken);
                return missing?.Code == BankDebitNotFound
                    ? BankInquiryOutcome.NotFound
                    : BankInquiryOutcome.Unknown;

            default:
                return BankInquiryOutcome.Unknown;
        }
    }
}
