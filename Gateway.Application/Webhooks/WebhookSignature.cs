using System.Security.Cryptography;
using System.Text;

namespace Gateway.Application.Webhooks;

public static class WebhookSignature
{
    public static string Compute(string secret, string timestamp, string rawBody)
    {
        var payload = Encoding.UTF8.GetBytes(timestamp + "." + rawBody);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool Matches(string secret, string timestamp, string rawBody, string signature)
    {
        var expected = Compute(secret, timestamp, rawBody);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(signature);
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
