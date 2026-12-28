namespace MockBank.Application.Debits;

public sealed class DebitException : Exception
{
    public DebitException(int statusCode, string code, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }

    public string Code { get; }
}

public sealed class DuplicateGatewayReferenceException : Exception
{
}

public static class DebitErrorCodes
{
    public const string InvalidAmount = "INVALID_AMOUNT";
    public const string InvalidGatewayReference = "INVALID_GATEWAY_REFERENCE";
    public const string AccountNotFound = "ACCOUNT_NOT_FOUND";
    public const string GatewayReferenceConflict = "GATEWAY_REFERENCE_CONFLICT";
    public const string InsufficientFunds = "INSUFFICIENT_FUNDS";
    public const string AccountSuspended = "ACCOUNT_SUSPENDED";
    public const string BankUnavailable = "BANK_UNAVAILABLE";
    public const string BankDebitNotFound = "BANK_DEBIT_NOT_FOUND";
}
