namespace StudioB2B.Domain.Options;

/// <summary>
/// Вход в один тенант по учётной записи Studio2. Выключен, пока не заданы адрес, тенант и общий секрет.
/// </summary>
public class Studio2SsoOptions
{
    public const string SectionName = "Studio2Sso";

    /// <summary>Адрес Studio2, общий для браузера и запросов сервер-сервер.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Общий с Studio2 секрет, не короче 32 символов.</summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>Субдомен единственного тенанта, куда пускают пользователей Studio2.</summary>
    public string Tenant { get; set; } = string.Empty;

    public bool IsEnabledFor(string? subdomain) =>
        Secret.Length >= 32
        && !string.IsNullOrWhiteSpace(Tenant)
        && string.Equals(Tenant, subdomain, StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(Url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback);
}
