namespace MockBank.Domain;

public static class AccountBehavior
{
    public const string Succeed = "SUCCEED";
    public const string InsufficientFunds = "INSUFFICIENT_FUNDS";
    public const string SucceedThenDelay = "SUCCEED_THEN_DELAY";
    public const string Unavailable = "UNAVAILABLE";
    public const string Suspended = "SUSPENDED";
}

public static class AccountStatus
{
    public const string Active = "ACTIVE";
    public const string Suspended = "SUSPENDED";
}

public static class BankTransactionStatus
{
    public const string Succeeded = "SUCCEEDED";
    public const string Failed = "FAILED";
}

public static class TestAccounts
{
    public const string Succeed = "1000000001";
    public const string InsufficientFunds = "1000000002";
    public const string SucceedThenDelay = "1000000003";
    public const string Unavailable = "1000000004";
    public const string Suspended = "1000000005";
}
