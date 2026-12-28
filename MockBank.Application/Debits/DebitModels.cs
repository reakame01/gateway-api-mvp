namespace MockBank.Application.Debits;

public sealed record DebitCommand(
    string? GatewayReference,
    string? AccountNo,
    long? Amount,
    bool AmountIsNonInteger);

public sealed record DebitRecord(
    string Id,
    string GatewayReference,
    string AccountNo,
    long Amount,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record DebitResult(
    int StatusCode,
    DebitRecord? Record,
    string? ErrorCode,
    string? ErrorMessage,
    bool DelayResponse);

public sealed record MockBankSettings(TimeSpan SlowResponseDelay)
{
    public static readonly TimeSpan DefaultSlowResponseDelay = TimeSpan.FromSeconds(10);
}
