namespace CloudFlow.Core.Identity;

/// <summary>能够按 Azure 声明质询为<b>既有账户</b>重新验证身份的身份 Provider。</summary>
public interface IClaimsChallengeSignIn
{
    /// <param name="account">要重新验证的既有账户。</param>
    /// <param name="tenantId">发出质询的操作所在租户。</param>
    /// <param name="claims">Base64 形式的声明质询。</param>
    /// <param name="onSignInMessage">实时接收登录指引（设备码与网址）；使用系统浏览器的实现可忽略。</param>
    /// <param name="cancellationToken">取消验证。</param>
    Task ReauthenticateAsync(
        CloudAccount account,
        string tenantId,
        string claims,
        Action<string> onSignInMessage,
        CancellationToken cancellationToken = default);
}
