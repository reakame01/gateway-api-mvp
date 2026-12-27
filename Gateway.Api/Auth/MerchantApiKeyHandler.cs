using System.Security.Claims;
using System.Text.Encodings.Web;
using Gateway.Infrastructure.Persistence;
using Gateway.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Gateway.Api.Auth;

public sealed class MerchantApiKeyHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    GatewayDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "MerchantApiKey";
    public const string MerchantIdClaim = "merchant_id";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var headerValues))
        {
            return AuthenticateResult.Fail("Missing API key.");
        }

        var header = headerValues.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.Fail("Missing API key.");
        }

        var apiKey = header["Bearer ".Length..].Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return AuthenticateResult.Fail("Missing API key.");
        }

        // Hash before lookup so the raw key is never stored or written to logs.
        var apiKeyHash = ApiKeyHasher.Hash(apiKey);
        var merchant = await db.Merchants
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.ApiKeyHash == apiKeyHash, Context.RequestAborted);

        if (merchant is null)
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, merchant.Id),
                new Claim(MerchantIdClaim, merchant.Id)
            ],
            SchemeName);

        return AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.ContentType = "application/json";
        return Response.WriteAsync("""{"code":"UNAUTHORIZED","message":"A valid merchant API key is required."}""");
    }
}
