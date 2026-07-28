using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;
using netbot.Infrastructure.ControlPlane;

namespace netbot.Api.Security;

internal sealed class ControlTokenService(ControlAuthConfiguration configuration, ControlPlaneIdentityService identityService)
{
    public Task<ControlPlaneAuthenticatedOperator?> AuthenticateAsync(string providedToken, CancellationToken cancellationToken)
        => identityService.AuthenticateOperatorAsync(providedToken, cancellationToken);

    public ControlAccessTokenResponse CreateAccessToken(ControlPlaneAuthenticatedOperator principal)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(configuration.AccessTokenLifetime);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, principal.Subject),
            new(ClaimTypes.Name, principal.DisplayName),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(ClaimTypes.Role, "admin")
        };

        var token = new JwtSecurityToken(
            issuer: configuration.Issuer,
            audience: configuration.Audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: new SigningCredentials(configuration.CreateSecurityKey(), SecurityAlgorithms.HmacSha256));

        return new ControlAccessTokenResponse(
            AccessToken: new JwtSecurityTokenHandler().WriteToken(token),
            ExpiresAt: expiresAt,
            TokenType: "Bearer");
    }
}

internal sealed record ControlAccessTokenResponse(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    string TokenType);