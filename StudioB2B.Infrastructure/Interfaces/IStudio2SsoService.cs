using StudioB2B.Shared;

namespace StudioB2B.Infrastructure.Interfaces;

/// <summary>Итог входа по тикету Studio2: либо учётная запись тенанта, либо текст отказа.</summary>
public sealed record Studio2SignInResult(
    AccountLoginResultDto? Account,
    string? Studio2UserId = null,
    string? SecurityStamp = null,
    string? Error = null);

public interface IStudio2SsoService
{
    /// <summary>Настроен ли вход через Studio2 для текущего тенанта.</summary>
    bool IsEnabled { get; }

    /// <summary>Адрес Studio2, выдающий тикет; state браузер сверит на возврате.</summary>
    string StartUrl(string state);

    Task<Studio2SignInResult> SignInAsync(string ticket, CancellationToken ct = default);

    /// <summary>false — сессию пора закрыть; null — Studio2 не ответила, решать позже.</summary>
    Task<bool?> IsStillActiveAsync(string studio2UserId, string securityStamp, Guid tenantUserId, CancellationToken ct = default);
}
