using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace netbot.Api.Security;

internal sealed record ControlAuthConfiguration(
    string BootstrapToken,
    string JwtSigningKey,
    string Issuer,
    string Audience,
    TimeSpan AccessTokenLifetime)
{
    public static ControlAuthConfiguration Load(IConfiguration configuration)
    {
        var bootstrapToken = configuration["NETBOT_CONTROL_BOOTSTRAP_TOKEN"];
        if (string.IsNullOrWhiteSpace(bootstrapToken))
        {
            throw new InvalidOperationException("NETBOT_CONTROL_BOOTSTRAP_TOKEN is required for netbot.Api.");
        }

        var signingKey = configuration["NETBOT_CONTROL_JWT_SIGNING_KEY"];
        if (string.IsNullOrWhiteSpace(signingKey) || signingKey.Trim().Length < 32)
        {
            throw new InvalidOperationException("NETBOT_CONTROL_JWT_SIGNING_KEY is required and must be at least 32 characters.");
        }

        var issuer = configuration["NETBOT_CONTROL_TOKEN_ISSUER"] ?? "netbot-api";
        var audience = configuration["NETBOT_CONTROL_TOKEN_AUDIENCE"] ?? "netbot-clients";
        var lifetimeMinutes = int.TryParse(configuration["NETBOT_CONTROL_ACCESS_TOKEN_MINUTES"], out var parsed)
            && parsed > 0
            ? parsed
            : 15;

        return new ControlAuthConfiguration(
            BootstrapToken: bootstrapToken,
            JwtSigningKey: signingKey,
            Issuer: issuer,
            Audience: audience,
            AccessTokenLifetime: TimeSpan.FromMinutes(lifetimeMinutes));
    }

    public SymmetricSecurityKey CreateSecurityKey()
    {
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSigningKey));
    }

    public TokenValidationParameters CreateValidationParameters()
    {
        return new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = CreateSecurityKey(),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    }
}