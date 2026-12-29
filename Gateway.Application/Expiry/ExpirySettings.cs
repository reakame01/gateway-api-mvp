namespace Gateway.Application.Expiry;

public sealed record ExpirySettings(bool Enabled, TimeSpan PollInterval, int BatchSize)
{
    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Expiry:PollInterval must be positive.");
        }

        if (BatchSize < 1)
        {
            throw new InvalidOperationException("Expiry:BatchSize must be at least 1.");
        }
    }
}
