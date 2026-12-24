using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using StudioB2B.Domain.Options;
using StudioB2B.Infrastructure.Interfaces;
using StudioB2B.Shared;
using StudioB2B.Web.Services;

namespace StudioB2B.Web.Controllers;

[Route("api/auth")]
[ApiController]
public class AccountController : ControllerBase
{
    private readonly IAccountService _accountService;
    private readonly ITenantProvider _tenantProvider;
    private readonly JwtOptions _jwtOptions;
    private readonly ILogger<AccountController> _logger;

    public AccountController(
        IAccountService accountService,
        ITenantProvider tenantProvider,
        IOptions<JwtOptions> jwtOptions,
        ILogger<AccountController> logger)
    {
        _accountService = accountService;
        _tenantProvider = tenantProvider;
        _jwtOptions = jwtOptions.Value;
        _logger = logger;
    }

    /// <summary>
    /// Шаг 1 входа: проверяет учётные данные и отправляет код на email.
    /// Если для тенанта отключён код подтверждения — сразу возвращает JWT.
    /// </summary>
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginDto request, CancellationToken ct = default)
    {
        if (!_tenantProvider.IsResolved)
            return BadRequest(new { error = "Tenant not resolved" });

        var result = await _accountService.InitiateLoginAsync(request.Email, request.Password, ct);

        if (result is null)
        {
            _logger.LogWarning("Login failed for {Email}", request.Email);
            return Unauthorized(new { error = "Неверный email или пароль" });
        }

        if (result.DirectLogin is not null)
        {
            var directToken = GenerateJwtToken(
                result.DirectLogin.UserId, result.DirectLogin.Email,
                result.DirectLogin.IsFullAccess, result.DirectLogin.RoleNames);
            var expiresMinutesDirect = _jwtOptions.ExpiresMinutes;
            _logger.LogInformation("User {Email} logged in directly (no code required)", request.Email);
            return Ok(new { requiresVerification = false, token = directToken, expiresAt = DateTime.UtcNow.AddMinutes(expiresMinutesDirect) });
        }

        _logger.LogInformation("Login code sent to {Email}", request.Email);
        return Ok(new { requiresVerification = true });
    }

    /// <summary>
    /// Шаг 2 входа: подтверждает код и возвращает JWT-токен.
    /// </summary>
    [HttpPost("verify-login")]
    public async Task<IActionResult> VerifyLogin([FromBody] VerifyLoginRequest request, CancellationToken ct = default)
    {
        if (!_tenantProvider.IsResolved)
            return BadRequest(new { error = "Tenant not resolved" });

        var result = await _accountService.VerifyLoginCodeAsync(request.Email, request.Code, ct);

        if (result is null)
        {
            _logger.LogWarning("Login code verification failed for {Email}", request.Email);
            return BadRequest(new { error = "Неверный или устаревший код. Запросите новый." });
        }

        var token = GenerateJwtToken(result.UserId, result.Email, result.IsFullAccess, result.RoleNames);
        var expiresMinutes = _jwtOptions.ExpiresMinutes;

        _logger.LogInformation("User {Email} logged in successfully", result.Email);
        return Ok(new { token, expiresAt = DateTime.UtcNow.AddMinutes(expiresMinutes) });
    }

    /// <summary>
    /// Повторная отправка кода входа.
    /// </summary>
    [HttpPost("resend-login-code")]
    public async Task<IActionResult> ResendLoginCode([FromBody] ResendLoginCodeRequest request, CancellationToken ct = default)
    {
        if (!_tenantProvider.IsResolved)
            return BadRequest(new { error = "Tenant not resolved" });

        var ok = await _accountService.ResendLoginCodeAsync(request.Email, ct);

        if (!ok)
        {
            _logger.LogWarning("Resend login code failed for {Email}", request.Email);
            return BadRequest(new { error = "Пользователь не найден" });
        }

        _logger.LogInformation("Login code resent to {Email}", request.Email);
        return Ok(new { requiresVerification = true });
    }

    /// <summary>
    /// Меняет одноразовый тикет Studio2 на JWT тенанта.
    /// </summary>
    [HttpPost("studio2/exchange")]
    public async Task<IActionResult> Studio2Exchange(
        [FromBody] Studio2ExchangeRequest request,
        [FromServices] IStudio2SsoService sso,
        CancellationToken ct = default)
    {
        if (!_tenantProvider.IsResolved || !sso.IsEnabled)
            return NotFound();

        var signIn = await sso.SignInAsync(request.Ticket, ct);
        if (signIn.Account is null)
            return Unauthorized(new { error = signIn.Error });

        var account = signIn.Account;
        var lifetime = Studio2SessionMinutes;
        var token = BuildToken(account.UserId, account.Email, account.IsFullAccess, account.RoleNames,
            [
                new Claim(JwtAuthenticationStateProvider.Studio2UserClaim, signIn.Studio2UserId!),
                new Claim(JwtAuthenticationStateProvider.Studio2StampClaim, signIn.SecurityStamp ?? string.Empty)
            ], lifetime);

        _logger.LogInformation("User {Email} logged in through Studio2", account.Email);
        return Ok(new { token, expiresAt = DateTime.UtcNow.AddMinutes(lifetime) });
    }

    /// <summary>
    /// Перевыпускает JWT с актуальными ролями текущего пользователя.
    /// </summary>
    [HttpGet("refresh")]
    [Authorize]
    public async Task<IActionResult> Refresh([FromServices] IStudio2SsoService sso, CancellationToken ct = default)
    {
        if (!_tenantProvider.IsResolved)
            return BadRequest(new { error = "Tenant not resolved" });

        var subClaim = User.FindFirstValue(ClaimTypes.NameIdentifier)
                       ?? User.FindFirstValue(JwtRegisteredClaimNames.Sub);

        if (!Guid.TryParse(subClaim, out var userId))
            return Unauthorized(new { error = "Invalid token" });

        var result = await _accountService.RefreshAsync(userId, ct);

        if (result is null)
            return Unauthorized(new { error = "User not found or inactive" });

        // Сессия через Studio2 остаётся такой и после перевыпуска.
        var studio2Claims = User.Claims
            .Where(c => c.Type is JwtAuthenticationStateProvider.Studio2UserClaim or JwtAuthenticationStateProvider.Studio2StampClaim)
            .ToList();

        var expiresMinutes = _jwtOptions.ExpiresMinutes;
        if (studio2Claims.Count > 0)
        {
            var studio2UserId = User.FindFirstValue(JwtAuthenticationStateProvider.Studio2UserClaim);
            var stamp = User.FindFirstValue(JwtAuthenticationStateProvider.Studio2StampClaim);
            if (studio2UserId is null || stamp is null
                || await sso.IsStillActiveAsync(studio2UserId, stamp, userId, ct) != true)
                return Unauthorized(new { error = "Studio2 session is not active" });

            expiresMinutes = Studio2SessionMinutes;
        }

        var token = BuildToken(result.UserId, result.Email, result.IsFullAccess, result.RoleNames,
            studio2Claims, expiresMinutes);

        return Ok(new { token, expiresAt = DateTime.UtcNow.AddMinutes(expiresMinutes) });
    }

    /// <summary>Сессия через Studio2 не длиннее сессии самой Studio2 (8 часов).</summary>
    private int Studio2SessionMinutes => Math.Min(_jwtOptions.ExpiresMinutes, 8 * 60);

    private string GenerateJwtToken(Guid userId, string email, bool isFullAccess, IEnumerable<string> roleNames)
        => BuildToken(userId, email, isFullAccess, roleNames, [], _jwtOptions.ExpiresMinutes);

    private string BuildToken(Guid userId, string email, bool isFullAccess, IEnumerable<string> roleNames,
        IEnumerable<Claim> extraClaims, int expiresMinutes)
    {
        var secret = _jwtOptions.Secret;
        var issuer = _jwtOptions.Issuer;
        var audience = _jwtOptions.Audience;

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new(JwtRegisteredClaimNames.Email, email),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        if (isFullAccess)
            claims.Add(new Claim("full_access", "true"));

        foreach (var role in roleNames)
            claims.Add(new Claim(ClaimTypes.Role, role));

        claims.AddRange(extraClaims);

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(expiresMinutes),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public record VerifyLoginRequest(string Email, string Code);

    public record ResendLoginCodeRequest(string Email);

    public record Studio2ExchangeRequest(string Ticket);
}
