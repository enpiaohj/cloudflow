using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace CloudFlow.Core.Identity;

/// <summary>
/// Azure 返回的声明质询（<c>401 + WWW-Authenticate: error="insufficient_claims", claims="..."</c>）：
/// 当前令牌缺少所需声明（典型是 MFA），必须带着质询重新交互登录。
/// </summary>
public static partial class ClaimsChallenge
{
    /// <summary>任务失败时展示的文案；UI 也据此识别"该任务是因为需要验证身份而失败"。</summary>
    public const string RequiredMessage =
        "Azure 要求先验证身份（多重身份验证），才能执行此操作。验证后请重新提交。";

    [GeneratedRegex("error\\s*=\\s*\"insufficient_claims\"", RegexOptions.IgnoreCase)]
    private static partial Regex InsufficientClaimsPattern();

    [GeneratedRegex("claims\\s*=\\s*\"(?<claims>[A-Za-z0-9+/_=-]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ClaimsPattern();

    /// <summary>
    /// 从 WWW-Authenticate 头解析质询，返回标准 Base64 形式。
    /// 内容会作为参数传给 Azure CLI，因此只接受能解码为 JSON 对象的 Base64。
    /// </summary>
    public static bool TryParse(string? wwwAuthenticate, out string claims)
    {
        claims = string.Empty;
        if (string.IsNullOrEmpty(wwwAuthenticate) || !InsufficientClaimsPattern().IsMatch(wwwAuthenticate))
        {
            return false;
        }

        var match = ClaimsPattern().Match(wwwAuthenticate);
        if (!match.Success)
        {
            return false;
        }

        var value = match.Groups["claims"].Value.Replace('-', '+').Replace('_', '/').TrimEnd('=');
        value = value.PadRight(value.Length + (4 - value.Length % 4) % 4, '=');
        var buffer = new byte[value.Length];
        if (!Convert.TryFromBase64String(value, buffer, out var length) ||
            !Encoding.UTF8.GetString(buffer, 0, length).TrimStart().StartsWith('{'))
        {
            return false;
        }

        claims = value;
        return true;
    }

    /// <summary>把 Base64 质询还原为 JSON（MSAL 的 WithClaims 要求 JSON 原文）。</summary>
    public static string Decode(string claims) => Encoding.UTF8.GetString(Convert.FromBase64String(claims));
}

/// <summary>
/// 待处理的声明质询，按"账户 + 租户"各保留最新一条。只存内存。
/// 请求管道写入，UI 在任务因此失败后取走。
/// </summary>
public sealed class ClaimsChallengeStore
{
    private readonly ConcurrentDictionary<(string AccountId, string TenantId), string> _pending = new();

    public void Report(string accountId, string tenantId, string claims) =>
        _pending[(accountId, tenantId)] = claims;

    public bool TryTake(string accountId, string tenantId, out string claims)
    {
        var found = _pending.TryRemove((accountId, tenantId), out var value);
        claims = value ?? string.Empty;
        return found;
    }
}
