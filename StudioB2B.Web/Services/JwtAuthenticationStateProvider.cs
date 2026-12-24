using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using StudioB2B.Domain.Options;
using StudioB2B.Infrastructure.Interfaces;

namespace StudioB2B.Web.Services;

/// <summary>
/// AuthenticationStateProvider на основе JWT, хранящегося в localStorage.
/// </summary>
public class JwtAuthenticationStateProvider : AuthenticationStateProvider, IDisposable
{
    private const string TokenKey = "auth_token";
    private const string MasterTokenKey = "master_auth_token";

    /// <summary>Пользователь сам нажал «Выйти»: не возвращать его сразу через Studio2.</summary>
    public const string SignedOutKey = "studio2_signed_out";

    public const string Studio2UserClaim = "studio2_uid";
    public const string Studio2StampClaim = "studio2_stamp";

    private static readonly TimeSpan RevalidationInterval = TimeSpan.FromMinutes(5);
    private readonly IJSRuntime _js;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IServiceProvider _services;
    private readonly JwtOptions _jwtOptions;
    private CancellationTokenSource? _expiryCts;
    private CancellationTokenSource? _revalidationCts;
    private string? _revalidatedToken;

    public JwtAuthenticationStateProvider(
        IJSRuntime js,
        IHttpClientFactory httpFactory,
        IServiceProvider services,
        IOptions<JwtOptions> jwtOptions)
    {
        _js = js;
        _httpFactory = httpFactory;
        _services = services;
        _jwtOptions = jwtOptions.Value;
    }

    public override async Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        try
        {
            var token = await _js.InvokeAsync<string?>("localStorage.getItem", TokenKey);
            if (string.IsNullOrWhiteSpace(token))
                return Anonymous();

            var principal = ParseToken(token);
            if (principal is null)
                return Anonymous();

            ScheduleTokenExpiry(token);
            ScheduleRevalidation(token, principal);
            return new AuthenticationState(principal);
        }
        catch
        {
            return Anonymous();
        }
    }

    public async Task LoginAsync(string token)
    {
        await _js.InvokeVoidAsync("localStorage.setItem", TokenKey, token);
        await _js.InvokeVoidAsync("localStorage.removeItem", SignedOutKey);
        var principal = ParseToken(token) ?? new ClaimsPrincipal(new ClaimsIdentity());
        ScheduleTokenExpiry(token);
        ScheduleRevalidation(token, principal);
        NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(principal)));
    }

    public async Task LogoutAsync()
    {
        await _js.InvokeVoidAsync("localStorage.setItem", SignedOutKey, "1");
        await EndSessionAsync();
    }

    private async Task EndSessionAsync()
    {
        CancelExpiry();
        CancelRevalidation();
        await _js.InvokeVoidAsync("localStorage.removeItem", TokenKey);
        NotifyAuthenticationStateChanged(Task.FromResult(Anonymous()));
    }

    private void ScheduleTokenExpiry(string token)
    {
        try
        {
            CancelExpiry();
            var handler = new JwtSecurityTokenHandler();
            if (!handler.CanReadToken(token)) return;
            var jwt = handler.ReadJwtToken(token);
            var delay = jwt.ValidTo - DateTime.UtcNow;
            if (delay <= TimeSpan.Zero) return;

            var cts = new CancellationTokenSource();
            _expiryCts = cts;
            _ = Task.Delay(delay, cts.Token).ContinueWith(t =>
            {
                if (!t.IsCanceled)
                    NotifyAuthenticationStateChanged(Task.FromResult(Anonymous()));
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private void CancelExpiry()
    {
        _expiryCts?.Cancel();
        _expiryCts?.Dispose();
        _expiryCts = null;
    }

    /// <summary>
    /// Сессия, открытая через Studio2, живёт, пока пользователя не отключили и он не сменил пароль.
    /// </summary>
    private void ScheduleRevalidation(string token, ClaimsPrincipal principal)
    {
        var studio2UserId = principal.FindFirst(Studio2UserClaim)?.Value;
        var stamp = principal.FindFirst(Studio2StampClaim)?.Value;
        if (studio2UserId is null || stamp is null
            || !Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId))
            return;

        if (_revalidatedToken == token) return;
        CancelRevalidation();
        _revalidatedToken = token;
        _revalidationCts = new CancellationTokenSource();
        _ = RevalidateAsync(studio2UserId, stamp, userId, _revalidationCts.Token);
    }

    private async Task RevalidateAsync(string studio2UserId, string stamp, Guid userId, CancellationToken ct)
    {
        try
        {
            var sso = _services.GetRequiredService<IStudio2SsoService>();
            using var timer = new PeriodicTimer(RevalidationInterval);
            do
            {
                if (await sso.IsStillActiveAsync(studio2UserId, stamp, userId, ct) == false)
                {
                    await EndSessionAsync();
                    return;
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or JSDisconnectedException)
        {
            // Круг закрыт или сессия завершена
        }
        catch (Exception ex)
        {
            _services.GetRequiredService<ILogger<JwtAuthenticationStateProvider>>()
                .LogError(ex, "Studio2 session revalidation failed");
            _revalidatedToken = null;
        }
    }

    private void CancelRevalidation()
    {
        _revalidatedToken = null;
        _revalidationCts?.Cancel();
        _revalidationCts = null;
    }

    public void Dispose()
    {
        CancelRevalidation();
        CancelExpiry();
        GC.SuppressFinalize(this);
    }

    public async Task<string?> GetTokenAsync()
    {
        try { return await _js.InvokeAsync<string?>("localStorage.getItem", TokenKey); }
        catch { return null; }
    }

    /// <summary>
    /// Перевыпускает JWT для текущего пользователя с актуальными ролями из БД.
    /// Обновляет localStorage и уведомляет Blazor об изменении состояния аутентификации.
    /// </summary>
    public async Task RefreshAsync()
    {
        try
        {
            var currentToken = await GetTokenAsync();
            if (string.IsNullOrWhiteSpace(currentToken)) return;

            using var request = new HttpRequestMessage(HttpMethod.Get, "api/auth/refresh");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", currentToken);

            var client = _httpFactory.CreateClient("Anonymous");
            var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode) return;

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("token", out var tokenEl)) return;

            var newToken = tokenEl.GetString();
            if (string.IsNullOrWhiteSpace(newToken)) return;

            await LoginAsync(newToken);
        }
        catch
        {
            // Не мешаем работе приложения при ошибке обновления токена
        }
    }

    public async Task MasterLoginAsync(string token)
    {
        await _js.InvokeVoidAsync("localStorage.setItem", MasterTokenKey, token);
    }

    public async Task MasterLogoutAsync()
    {
        await _js.InvokeVoidAsync("localStorage.removeItem", MasterTokenKey);
    }

    public async Task<bool> IsMasterAuthenticatedAsync()
    {
        try
        {
            var token = await _js.InvokeAsync<string?>("localStorage.getItem", MasterTokenKey);
            if (string.IsNullOrWhiteSpace(token)) return false;
            var principal = ParseToken(token);
            return principal is not null;
        }
        catch { return false; }
    }

    /// <summary>
    /// Читает claims из master JWT: email, given_name, family_name, middle_name, roles.
    /// </summary>
    public async Task<MasterUserInfo?> GetMasterUserInfoAsync()
    {
        try
        {
            var token = await _js.InvokeAsync<string?>("localStorage.getItem", MasterTokenKey);
            if (string.IsNullOrWhiteSpace(token)) return null;

            if (ParseToken(token) is null) return null;

            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);

            var email = jwt.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.Email)?.Value ?? "";
            var firstName = jwt.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.GivenName)?.Value ?? "";
            var lastName = jwt.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.FamilyName)?.Value ?? "";
            var middleName = jwt.Claims.FirstOrDefault(c => c.Type == "middle_name")?.Value;
            var roles = jwt.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value).ToList();
            var subClaim = jwt.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.Sub)?.Value;
            var userId = subClaim is not null && Guid.TryParse(subClaim, out var parsed) ? parsed : Guid.Empty;

            return new MasterUserInfo(userId, email, firstName, lastName, middleName, roles);
        }
        catch { return null; }
    }

    private static AuthenticationState Anonymous()
        => new(new ClaimsPrincipal(new ClaimsIdentity()));

    private ClaimsPrincipal? ParseToken(string token) => JwtTokenReader.Read(token, _jwtOptions);
}

