using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.IdentityModel.Tokens;
using StudioB2B.Domain.Options;
using StudioB2B.Web.Services;
using Xunit;

namespace StudioB2B.Tests.Unit.Auth;

/// <summary>Токен из localStorage принимается только с нашей подписью.</summary>
public class JwtTokenReaderTests
{
    private static readonly JwtOptions Options = new()
    {
        Secret = new string('x', 64), Issuer = "test-issuer", Audience = "test-audience", ExpiresMinutes = 60
    };

    private static string Token(string? secret, DateTime? expires = null)
    {
        var credentials = secret is null
            ? null
            : new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            Options.Issuer, Options.Audience,
            [new Claim("sub", Guid.NewGuid().ToString()), new Claim("full_access", "true")],
            expires: expires ?? DateTime.UtcNow.AddMinutes(5),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public void Signed_token_is_accepted_with_mapped_claims()
    {
        var principal = JwtTokenReader.Read(Token(Options.Secret), Options);

        principal.Should().NotBeNull();
        principal!.FindFirst(ClaimTypes.NameIdentifier).Should().NotBeNull();
        principal.IsInRole("Admin").Should().BeTrue();
    }

    [Fact]
    public void Unsigned_token_is_rejected()
        => JwtTokenReader.Read(Token(secret: null), Options).Should().BeNull();

    [Fact]
    public void Token_signed_with_another_key_is_rejected()
        => JwtTokenReader.Read(Token(new string('y', 64)), Options).Should().BeNull();

    [Fact]
    public void Expired_token_is_rejected()
        => JwtTokenReader.Read(Token(Options.Secret, DateTime.UtcNow.AddMinutes(-1)), Options).Should().BeNull();

    [Fact]
    public void Garbage_is_rejected()
        => JwtTokenReader.Read("not-a-token", Options).Should().BeNull();
}
