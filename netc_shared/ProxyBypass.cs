namespace NetcShared;

/// <summary>
/// Локальные/частные адреса, которые не должны идти через локальный HTTP-прокси
/// фильтра сайтов и блокировки интернета. Фильтр и так считает такие адреса
/// локальными (<see cref="SiteFilterCore.IsLocal(string)"/>), поэтому браузер
/// должен открывать их напрямую — иначе ломаются LAN-релей и внутренние сайты.
/// </summary>
public static class ProxyBypass
{
    public static readonly string[] LocalRules =
    {
        "localhost",
        "127.0.0.1",
        "[::1]",
        "<local>",
        "*.local",
        "*.lan",
        "*.home",
        "10.*",
        "192.168.*",
        "169.254.*",
        "172.16.*",
        "172.17.*",
        "172.18.*",
        "172.19.*",
        "172.20.*",
        "172.21.*",
        "172.22.*",
        "172.23.*",
        "172.24.*",
        "172.25.*",
        "172.26.*",
        "172.27.*",
        "172.28.*",
        "172.29.*",
        "172.30.*",
        "172.31.*",
    };

    private static readonly HashSet<string> LocalSet =
        new(LocalRules, StringComparer.OrdinalIgnoreCase);

    private static string[] Split(string? value) =>
        (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Добавить локальные исключения к пользовательскому ProxyOverride.</summary>
    public static string AddLocal(string? existing)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in Split(existing))
        {
            if (part.Length == 0 || !seen.Add(part)) continue;
            result.Add(part);
        }
        foreach (string rule in LocalRules)
        {
            if (seen.Add(rule)) result.Add(rule);
        }
        return string.Join(';', result);
    }

    /// <summary>Убрать только добавленные нами локальные исключения.</summary>
    public static string? RemoveLocal(string? value)
    {
        string[] left = Split(value).Where(p => p.Length > 0 && !LocalSet.Contains(p)).ToArray();
        return left.Length == 0 ? null : string.Join(';', left);
    }
}
