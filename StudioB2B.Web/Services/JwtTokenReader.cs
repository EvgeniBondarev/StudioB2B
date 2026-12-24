using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using StudioB2B.Domain.Options;

namespace StudioB2B.Web.Services;

/// <summary>
/// Разбор JWT из localStorage. Значение присылает браузер, поэтому подпись проверяется здесь же:
/// компоненты Blazor ходят в сервисы напрямую, мимо проверки JwtBearer.
/// </summary>
public static class JwtTokenReader
{
    public static ClaimsPrincipal? Read(string token, JwtOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Secret))
            return null;

        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                ValidIssuer = options.Issuer,
                ValidAudience = options.Audience,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Secret)),
                ClockSkew = TimeSpan.Zero
            }, out var validated);

            // Имена JWT ("sub", "email") переводим в ClaimTypes: их ждёт CurrentUserProvider.
            var map = JwtSecurityTokenHandler.DefaultInboundClaimTypeMap;
            var claims = ((JwtSecurityToken)validated).Claims
                .Select(c => map.TryGetValue(c.Type, out var mapped)
                    ? new Claim(mapped, c.Value, c.ValueType, c.Issuer)
                    : c)
                .ToList();

            // full_access=true даёт синтетическую роль Admin для проверок IsInRole("Admin").
            if (claims.Any(c => c.Type == "full_access" && c.Value == "true")
                && !claims.Any(c => c.Type == ClaimTypes.Role && c.Value == "Admin"))
            {
                claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            }

            return new ClaimsPrincipal(new ClaimsIdentity(claims, "jwt"));
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            return null;
        }
    }
}
