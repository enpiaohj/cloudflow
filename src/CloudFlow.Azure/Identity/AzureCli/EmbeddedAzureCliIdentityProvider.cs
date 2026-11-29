using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using CloudFlow.Core.Identity;

namespace CloudFlow.Azure.Identity.AzureCli;

/// <summary>
/// Personal Microsoft Account 身份 Provider（P0 Spike 步骤 5，规范 §三/§五/§七）。
/// 通过 CloudFlow 托管的 Azure CLI 私有 Runtime 完成登录、订阅发现与 Token 获取：
/// - 每个账户一个独立 Profile（AZURE_CONFIG_DIR 进程级隔离）；
/// - Token 只在内存中流转，绝不落盘/写日志（CLI 自身的 Token Cache 留在 Profile 内，CloudFlow 不读取）；
/// - CLI 仅用于身份链路，资源操作禁止走本类（规范 §二）。
/// </summary>
public sealed class EmbeddedAzureCliIdentityProvider : ICloudIdentityProvider, IInteractiveSignInProgress, IClaimsChallengeSignIn
{
    public const string AccountIdPrefix = "azurecli:";

    /// <summary>
    /// login / get-access-token 的默认超时。设备码需要用户切到浏览器完成登录，
    /// 采用与 Microsoft 设备码自身有效期一致的 15 分钟，避免用户尚未输码就被超时中断。
    /// </summary>
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromMinutes(15);

    private readonly IAzureCliProcessRunner _runner;
    private readonly IAzureCliProfileManager _profiles;
    private readonly Func<string> _resolveAzCmd;

    /// <summary>
    /// 幂等读操作（取令牌 / 列订阅）的瞬断重试次数。这些调用不产生副作用，重试成功即自愈；
    /// 网络瞬断（如代理握手 ConnectionReset）是"重试大概率成功"的失败，不该一次就判账户不可用。
    /// </summary>
    private const int MaxTransientRetries = 3;

    /// <summary>
    /// 令牌内存缓存：每次 <c>az account get-access-token</c> 都要拉起一个 Python 进程（数秒），
    /// 而一个页面通常并发发出多个 ARM 请求，没有缓存时会同时拉起多个 az 进程，是"读取慢 / 卡住"的主因。
    /// 只存内存、不落盘；到期前 <see cref="TokenExpirySkew"/> 即视为过期，避免拿到刚好失效的令牌。
    /// </summary>
    private readonly ConcurrentDictionary<string, CachedToken> _tokenCache = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _tokenLocks = new(StringComparer.Ordinal);

    /// <summary>缓存失效时递增：失效前已在途的取令牌请求，结果不得再写回缓存。</summary>
    private int _cacheGeneration;

    private static readonly TimeSpan TokenExpirySkew = TimeSpan.FromMinutes(5);

    /// <summary>响应里读不到有效期时的保守缓存时长（AAD 令牌通常 60–90 分钟）。</summary>
    private static readonly TimeSpan TokenFallbackLifetime = TimeSpan.FromMinutes(10);

    private sealed record CachedToken(string Value, DateTimeOffset ExpiresAt);

    public EmbeddedAzureCliIdentityProvider(
        IAzureCliProcessRunner runner,
        IAzureCliProfileManager profiles,
        string azCmdPath)
    {
        _runner = runner;
        _profiles = profiles;
        _resolveAzCmd = () => azCmdPath;
    }

    public EmbeddedAzureCliIdentityProvider(
        IAzureCliProcessRunner runner,
        IAzureCliProfileManager profiles,
        AzureCliRuntimeManager runtimeManager)
    {
        _runner = runner;
        _profiles = profiles;
        _resolveAzCmd = runtimeManager.ResolveAzCmd;
    }

    public AuthenticationProviderType Type => AuthenticationProviderType.EmbeddedAzureCli;

    public Task<CloudAccount> SignInAsync(CancellationToken cancellationToken = default)
        => SignInAsync(null, cancellationToken);

    /// <summary>
    /// 设备码登录（经本机实测：默认 WAM Broker 流在企业代理网络下不可用，设备码流稳定）。
    /// <paramref name="onSignInMessage"/> 实时收到 CLI 的登录提示（含设备码 URL 与代码），由 UI 展示。
    /// </summary>
    public async Task<CloudAccount> SignInAsync(
        Action<string>? onSignInMessage,
        CancellationToken cancellationToken = default)
    {
        var profileId = _profiles.CreateProfile();
        var profilePath = _profiles.GetProfilePath(profileId);

        // 登录是交互式设备码流、有副作用（创建 Profile），**不重试**——重试只会让用户
        // 连着走两遍设备码。但失败的措辞仍要按网络瞬断收敛成可行动的话，而不是给一段
        // Python traceback。
        AzureCliResult result;
        try
        {
            result = await _runner.RunAsync(new AzureCliInvocation
            {
                ExecutablePath = _resolveAzCmd(),
                Arguments = ["login", "--use-device-code", "--output", "json"],
                ConfigDirectory = profilePath,
                Timeout = AuthTimeout,
                OnOutputLine = onSignInMessage
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _profiles.DeleteProfile(profileId);
            throw;
        }

        if (!result.Succeeded)
        {
            _profiles.DeleteProfile(profileId);
            throw new AzureCliException(
                AzureCliFailure.Describe(
                    "个人账户登录",
                    result.ExitCode,
                    AzureCliOutputRedactor.Redact(result.StandardError)),
                result.ExitCode);
        }

        var loginRows = ParseJsonArray(result.StandardOutput);
        var username = loginRows
            .Select(row => GetJsonString(row, "user", "name"))
            .FirstOrDefault(value => !string.IsNullOrEmpty(value))
            ?? throw new AzureCliException("个人账户登录结果中未找到用户名，已回滚该 Profile。");

        // 主租户：后续按租户取 Token（az account get-access-token --tenant）需要
        var homeTenantId = loginRows
            .Select(row => GetJsonString(row, "tenantId"))
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));

        return new CloudAccount
        {
            AccountId = AccountIdPrefix + profileId,
            Username = username,
            DisplayName = username.Split('@')[0],
            ProviderType = AuthenticationProviderType.EmbeddedAzureCli,
            ProviderProfileId = profileId,
            HomeTenantId = homeTenantId
        };
    }

    public async Task<IReadOnlyList<SubscriptionProfile>> GetSubscriptionsAsync(
        CloudAccount account,
        CancellationToken cancellationToken = default)
    {
        var profilePath = ResolveProfilePath(account);

        var result = await RunWithTransientRetryAsync(
            "获取订阅列表",
            token => _runner.RunAsync(new AzureCliInvocation
            {
                ExecutablePath = _resolveAzCmd(),
                Arguments = ["account", "list", "--all", "--output", "json"],
                ConfigDirectory = profilePath
            }, token),
            cancellationToken).ConfigureAwait(false);

        var subscriptions = ParseJsonArray(result.StandardOutput)
            .Select(row => new SubscriptionProfile
            {
                SubscriptionId = GetJsonString(row, "id") ?? "",
                DisplayName = GetJsonString(row, "name") ?? "",
                TenantId = GetJsonString(row, "tenantId") ?? "",
                State = GetJsonString(row, "state") ?? "Enabled",
                IsSelected = true
            })
            .ToList();

        return subscriptions;
    }

    public async Task<CloudAccessToken> GetCredentialAsync(
        CloudCredentialContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.ProviderType != Type)
        {
            throw new ArgumentException(
                $"凭据上下文的 ProviderType 为 {context.ProviderType}，与 {Type} 不匹配。", nameof(context));
        }

        var profileId = context.ProviderProfileId
            ?? throw new ArgumentException("EmbeddedAzureCli 凭据上下文必须携带 ProviderProfileId。", nameof(context));
        if (!string.Equals(context.AccountId, AccountIdPrefix + profileId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "EmbeddedAzureCli 凭据上下文的 AccountId 与 ProviderProfileId 不一致。", nameof(context));
        }

        var profilePath = _profiles.GetProfilePath(profileId);

        return new CloudAccessToken
        {
            AcquireAsync = async (scopes, token) =>
            {
                // scope 形如 https://management.azure.com/.default → CLI 的 --resource 去掉 /.default 后缀
                var resource = (scopes.FirstOrDefault() ?? "https://management.azure.com/.default")
                    .Replace("/.default", string.Empty, StringComparison.OrdinalIgnoreCase);

                var cacheKey = $"{profileId}|{context.TenantId}|{resource}";
                if (TryGetCachedToken(cacheKey, out var cachedValue))
                {
                    return cachedValue;
                }

                // 同一个键只允许一个 az 进程在取令牌，其余并发请求等它的结果（单飞）
                var gate = _tokenLocks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (TryGetCachedToken(cacheKey, out cachedValue))
                    {
                        return cachedValue;
                    }

                    var generation = Volatile.Read(ref _cacheGeneration);
                    var result = await RunWithTransientRetryAsync(
                        "获取访问令牌",
                        t => _runner.RunAsync(new AzureCliInvocation
                        {
                            ExecutablePath = _resolveAzCmd(),
                            Arguments = ["account", "get-access-token",
                                "--resource", resource, "--tenant", context.TenantId, "--output", "json"],
                            ConfigDirectory = profilePath,
                            Timeout = AuthTimeout
                        }, t),
                        token).ConfigureAwait(false);

                    using var document = JsonDocument.Parse(result.StandardOutput);
                    var accessToken = document.RootElement.GetProperty("accessToken").GetString()
                        ?? throw new AzureCliException("访问令牌响应中 accessToken 为空。");

                    if (generation == Volatile.Read(ref _cacheGeneration))
                    {
                        _tokenCache[cacheKey] = new CachedToken(accessToken, ReadExpiry(document.RootElement));
                    }

                    return accessToken;
                }
                finally
                {
                    gate.Release();
                }
            }
        };
    }

    private bool TryGetCachedToken(string key, out string value)
    {
        if (_tokenCache.TryGetValue(key, out var cached) &&
            cached.ExpiresAt - TokenExpirySkew > DateTimeOffset.UtcNow)
        {
            value = cached.Value;
            return true;
        }

        value = string.Empty;
        return false;
    }

    /// <summary>优先读 <c>expires_on</c>（epoch 秒，新版 CLI），其次 <c>expiresOn</c>（本地时间文本）。</summary>
    private static DateTimeOffset ReadExpiry(JsonElement root)
    {
        if (root.TryGetProperty("expires_on", out var epoch) &&
            (epoch.ValueKind == JsonValueKind.Number && epoch.TryGetInt64(out var seconds) ||
             epoch.ValueKind == JsonValueKind.String && long.TryParse(epoch.GetString(), out seconds)))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        if (root.TryGetProperty("expiresOn", out var text) && text.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(text.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
        {
            return new DateTimeOffset(local);
        }

        return DateTimeOffset.UtcNow + TokenFallbackLifetime;
    }

    public async Task SignOutAsync(CloudAccount account, CancellationToken cancellationToken = default)
    {
        // 登出后不能再用缓存里的旧令牌
        InvalidateTokens(ResolveProfileId(account));

        // 仅登出（清除 CLI Token），不删除 Profile，避免影响后续重新登录（规范 §二十一 单账户登出隔离）
        await _profiles.LogoutAsync(ResolveProfileId(account), cancellationToken).ConfigureAwait(false);
    }

    private void InvalidateTokens(string profileId)
    {
        Interlocked.Increment(ref _cacheGeneration);
        var prefix = profileId + "|";
        foreach (var key in _tokenCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
        {
            _tokenCache.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// 在账户既有 Profile 内按声明质询重新做设备码登录。
    /// <c>--scope</c> 必须与取令牌时的资源（management.azure.com）一致：换成同义的
    /// management.core.windows.net 时，CLI 仍返回缓存里没有 MFA 声明的旧令牌（真实环境踩过）。
    /// </summary>
    public async Task ReauthenticateAsync(
        CloudAccount account,
        string tenantId,
        string claims,
        Action<string> onSignInMessage,
        CancellationToken cancellationToken = default)
    {
        var profileId = ResolveProfileId(account);
        var profilePath = _profiles.GetProfilePath(profileId);
        var result = await _runner.RunAsync(new AzureCliInvocation
        {
            ExecutablePath = _resolveAzCmd(),
            Arguments = ["login", "--tenant", tenantId,
                "--scope", "https://management.azure.com//.default",
                "--claims-challenge", claims, "--use-device-code", "--output", "json"],
            ConfigDirectory = profilePath,
            Timeout = AuthTimeout,
            OnOutputLine = onSignInMessage
        }, cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            throw new AzureCliException(
                AzureCliFailure.Describe(
                    "验证身份",
                    result.ExitCode,
                    AzureCliOutputRedactor.Redact(result.StandardError)),
                result.ExitCode);
        }

        InvalidateTokens(profileId);

        // 用户可能在浏览器里选了别的账户：必须从该 Profile 中移除，否则后续操作会用错身份
        var otherUsers = ParseJsonArray(result.StandardOutput)
            .Select(row => GetJsonString(row, "user", "name"))
            .OfType<string>()
            .Where(name => !string.Equals(name, account.Username, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (otherUsers.Count == 0)
        {
            return;
        }

        foreach (var user in otherUsers)
        {
            var logout = await _runner.RunAsync(new AzureCliInvocation
            {
                ExecutablePath = _resolveAzCmd(),
                Arguments = ["logout", "--username", user],
                ConfigDirectory = profilePath
            }, CancellationToken.None).ConfigureAwait(false);
            if (!logout.Succeeded)
            {
                throw new AzureCliException(
                    "登录的账户与当前账户不一致，且未能移除该登录。请在设置中移除当前账户后重新添加。");
            }
        }

        InvalidateTokens(profileId);
        throw new AzureCliException($"登录的账户与当前账户不一致。请使用 {account.Username} 重新验证。");
    }

    /// <summary>
    /// 幂等读操作的瞬断重试：只对 <see cref="AzureCliFailure.Classify"/> 判定为网络瞬断的
    /// 失败重试，其余（权限 / 参数 / 账户问题）不重试、原样抛。重试之间做指数退避；最后一次
    /// 失败用收敛后的可行动措辞抛出，不再把 az 的 Python traceback 原样甩给用户。
    /// </summary>
    private async Task<AzureCliResult> RunWithTransientRetryAsync(
        string operationName,
        Func<CancellationToken, Task<AzureCliResult>> run,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await run(cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                return result;
            }

            var redacted = AzureCliOutputRedactor.Redact(result.StandardError);
            var isTransient = AzureCliFailure.Classify(result.ExitCode, redacted).IsTransientNetwork;
            if (!isTransient || attempt >= MaxTransientRetries)
            {
                throw new AzureCliException(
                    AzureCliFailure.Describe(operationName, result.ExitCode, redacted),
                    result.ExitCode)
                {
                    IsTransientNetwork = isTransient
                };
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1))), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private string ResolveProfilePath(CloudAccount account)
    {
        return _profiles.GetProfilePath(ResolveProfileId(account));
    }

    private static string ResolveProfileId(CloudAccount account)
    {
        if (!account.AccountId.StartsWith(AccountIdPrefix, StringComparison.Ordinal) ||
            account.ProviderProfileId is null)
        {
            throw new ArgumentException(
                $"账户 {account.AccountId} 不是 Embedded Azure CLI 身份。", nameof(account));
        }

        return account.ProviderProfileId;
    }

    private static JsonElement[] ParseJsonArray(string json)
    {
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(element => element.Clone())];
    }

    private static string? GetJsonString(JsonElement row, params string[] path)
    {
        var current = row;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object ||
                !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : current.ToString();
    }
}
