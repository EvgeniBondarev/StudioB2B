using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StudioB2B.Domain.Entities;
using StudioB2B.Domain.Options;
using StudioB2B.Infrastructure.Interfaces;
using StudioB2B.Infrastructure.Persistence.Tenant;

namespace StudioB2B.Infrastructure.Services;

/// <summary>
/// Вход по учётной записи Studio2. Studio2 выдаёт браузеру одноразовый тикет, а этот сервис меняет его
/// на данные пользователя запросом сервер-сервер. Учётные записи сопоставляются по email.
/// </summary>
public class Studio2SsoService : IStudio2SsoService
{
    public const string HttpClientName = "Studio2Sso";

    private const string SecretHeader = "X-Sso-Secret";
    private const string Unavailable = "Studio2 недоступна. Попробуйте позже или войдите по паролю.";

    private readonly Studio2SsoOptions _options;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ITenantProvider _tenantProvider;
    private readonly ITenantDbContextFactory _dbContextFactory;
    private readonly IAccountService _accountService;
    private readonly ILogger<Studio2SsoService> _logger;

    public Studio2SsoService(
        IOptions<Studio2SsoOptions> options,
        IHttpClientFactory httpFactory,
        ITenantProvider tenantProvider,
        ITenantDbContextFactory dbContextFactory,
        IAccountService accountService,
        ILogger<Studio2SsoService> logger)
    {
        _options = options.Value;
        _httpFactory = httpFactory;
        _tenantProvider = tenantProvider;
        _dbContextFactory = dbContextFactory;
        _accountService = accountService;
        _logger = logger;
    }

    private sealed record Studio2User(string UserId, string Email, string Name, bool IsAdmin, string SecurityStamp);

    private sealed record Studio2Session(bool Active);

    public bool IsEnabled => _tenantProvider.IsResolved && _options.IsEnabledFor(_tenantProvider.Subdomain);

    public string StartUrl(string state) =>
        $"{_options.Url.TrimEnd('/')}/Sso/StudioB2B?state={Uri.EscapeDataString(state)}";

    public async Task<Studio2SignInResult> SignInAsync(string ticket, CancellationToken ct = default)
    {
        if (!IsEnabled)
            return Fail("Вход через Studio2 выключен.");

        Studio2User? studio2User;
        try
        {
            using var response = await SendAsync("redeem", new { ticket }, ct);
            if (response.StatusCode == HttpStatusCode.Gone)
                return Fail("Ссылка входа устарела или уже использована. Повторите вход.");

            response.EnsureSuccessStatusCode();
            studio2User = await response.Content.ReadFromJsonAsync<Studio2User>(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogError(ex, "Studio2 SSO redeem failed");
            return Fail(Unavailable);
        }

        if (studio2User is null || string.IsNullOrWhiteSpace(studio2User.Email))
            return Fail(Unavailable);

        await using var db = _dbContextFactory.CreateDbContext();
        var email = studio2User.Email.Trim().ToLowerInvariant();

        // Вместе с удалёнными: удалённый в StudioB2B не должен возвращаться через Studio2 новой записью.
        var user = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Email == email, ct);
        if (user is { IsActive: false } or { IsDeleted: true })
            return Fail("Доступ в StudioB2B отключён. Обратитесь к администратору.");

        if (user is null)
        {
            user = new TenantUser
            {
                Id = Guid.NewGuid(),
                Email = email,
                // Пароля у такой записи нет: случайный, никому не известный.
                HashPassword = BCrypt.Net.BCrypt.HashPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))),
                FirstName = studio2User.Name,
                LastName = string.Empty,
                IsActive = true
            };
            db.Users.Add(user);
            _logger.LogInformation("Studio2 SSO: created tenant user {Email}", email);
        }

        if (studio2User.IsAdmin)
            await GrantFullAccessAsync(db, user.Id, ct);

        await db.SaveChangesAsync(ct);

        var account = await _accountService.RefreshAsync(user.Id, ct);
        return account is null
            ? Fail("Не удалось войти. Обратитесь к администратору.")
            : new Studio2SignInResult(account, studio2User.UserId, studio2User.SecurityStamp);
    }

    public async Task<bool?> IsStillActiveAsync(
        string studio2UserId, string securityStamp, Guid tenantUserId, CancellationToken ct = default)
    {
        if (!IsEnabled)
            return false;

        await using var db = _dbContextFactory.CreateDbContext();
        if (!await db.Users.AnyAsync(u => u.Id == tenantUserId && u.IsActive && !u.IsDeleted, ct))
            return false;

        try
        {
            using var response = await SendAsync("validate", new { userId = studio2UserId, securityStamp }, ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<Studio2Session>(ct))?.Active;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "Studio2 SSO validation is unavailable");
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string action, object body, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.Url.TrimEnd('/')}/api/sso/studiob2b/{action}");
        request.Headers.Add(SecretHeader, _options.Secret);
        request.Content = JsonContent.Create(body);
        return await client.SendAsync(request, ct);
    }

    private static async Task GrantFullAccessAsync(TenantDbContext db, Guid userId, CancellationToken ct)
    {
        var permission = await db.Permissions.FirstOrDefaultAsync(p => p.IsFullAccess && !p.IsDeleted, ct);
        if (permission is null)
        {
            permission = new Permission { Id = Guid.NewGuid(), Name = "Администратор", IsFullAccess = true };
            db.Permissions.Add(permission);
        }

        if (!await db.UserPermissions.AnyAsync(p => p.UserId == userId && p.PermissionId == permission.Id, ct))
            db.UserPermissions.Add(new TenantUserPermission { UserId = userId, PermissionId = permission.Id });
    }

    private static Studio2SignInResult Fail(string error) => new(null, Error: error);
}
