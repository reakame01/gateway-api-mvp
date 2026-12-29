using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MerchantSimulator;

public sealed class WebhookReceiver(IConfiguration configuration, TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, byte> _received = new(StringComparer.Ordinal);

    public async Task<IResult> ReceiveAsync(HttpRequest request)
    {
        var eventId = request.Headers["X-Event-Id"].ToString();
        var timestampHeader = request.Headers["X-Timestamp"].ToString();
        var signature = request.Headers["X-Signature"].ToString();
        if (string.IsNullOrWhiteSpace(eventId)
            || string.IsNullOrWhiteSpace(signature)
            || signature.Length != 64
            || !long.TryParse(timestampHeader, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timestamp))
        {
            return Error(StatusCodes.Status400BadRequest, "INVALID_WEBHOOK_HEADERS");
        }

        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var rawBody = await reader.ReadToEndAsync();
        JsonDocument body;
        try
        {
            body = JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            return Error(StatusCodes.Status401Unauthorized, "INVALID_SIGNATURE");
        }

        using (body)
        {
            var merchantId = body.RootElement.TryGetProperty("merchantId", out var merchantProperty)
                ? merchantProperty.GetString()
                : null;
            var secret = string.IsNullOrWhiteSpace(merchantId)
                ? null
                : configuration[$"Webhook:Secrets:{merchantId}"];
            if (string.IsNullOrWhiteSpace(secret) || !SignatureMatches(secret, timestampHeader, rawBody, signature))
            {
                return Error(StatusCodes.Status401Unauthorized, "INVALID_SIGNATURE");
            }

            var tolerance = configuration.GetValue("Webhook:TimestampTolerance", TimeSpan.FromMinutes(5));
            var sentAt = DateTimeOffset.FromUnixTimeSeconds(timestamp);
            if ((clock.GetUtcNow() - sentAt).Duration() > tolerance)
            {
                return Error(StatusCodes.Status401Unauthorized, "TIMESTAMP_EXPIRED");
            }

            var bodyId = body.RootElement.TryGetProperty("id", out var idProperty) ? idProperty.GetString() : null;
            if (!string.Equals(eventId, bodyId, StringComparison.Ordinal))
            {
                return Error(StatusCodes.Status400BadRequest, "INVALID_WEBHOOK_HEADERS");
            }

            if (!_received.TryAdd(eventId, 0))
            {
                return Error(StatusCodes.Status409Conflict, "DUPLICATE_EVENT_ID");
            }

            return Results.Json(new { received = true });
        }
    }

    private static bool SignatureMatches(string secret, string timestamp, string rawBody, string signature)
    {
        var expected = Convert.ToHexString(
            HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(secret),
                Encoding.UTF8.GetBytes(timestamp + "." + rawBody))).ToLowerInvariant();
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(signature);
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static IResult Error(int status, string code)
    {
        return Results.Json(new { code }, statusCode: status);
    }
}
