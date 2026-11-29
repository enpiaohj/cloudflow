using System.Windows;
using System.Windows.Interop;
using CloudFlow.App.ViewModels;
using CloudFlow.App.Views;
using CloudFlow.Azure.Identity;
using CloudFlow.Core.Identity;
using CloudFlow.Core.Operations;
using Microsoft.Extensions.Logging;

namespace CloudFlow.App.Infrastructure;

/// <summary>
/// 任务因 Azure 声明质询（MFA）失败时，询问用户是否验证身份。
/// 只负责换取新令牌，<b>绝不自动重做写操作</b>——由用户确认后重新提交。
/// </summary>
public sealed class ReauthCoordinator
{
    private readonly ClaimsChallengeStore _challenges;
    private readonly CloudAccountDirectory _directory;
    private readonly PersonalSignInViewModel _signIn;
    private readonly ILogger<ReauthCoordinator> _logger;
    private bool _isPrompting;

    public ReauthCoordinator(
        IJobStore jobStore,
        ClaimsChallengeStore challenges,
        CloudAccountDirectory directory,
        PersonalSignInViewModel signIn,
        ILogger<ReauthCoordinator> logger)
    {
        _challenges = challenges;
        _directory = directory;
        _signIn = signIn;
        _logger = logger;
        jobStore.JobChanged += OnJobChanged;
    }

    /// <summary>该任务是否因需要验证身份而失败；是则取走对应质询（每条质询只提示一次）。</summary>
    public static bool TryTakeChallenge(ClaimsChallengeStore challenges, OperationJob job, out string claims)
    {
        claims = string.Empty;
        return job.Status == JobStatus.Failed &&
               job.Error?.Contains(ClaimsChallenge.RequiredMessage, StringComparison.Ordinal) == true &&
               challenges.TryTake(job.AccountId, job.TenantId, out claims);
    }

    private void OnJobChanged(object? sender, OperationJob job)
    {
        if (!TryTakeChallenge(_challenges, job, out var claims))
        {
            return;
        }

        var accountId = job.AccountId;
        var tenantId = job.TenantId;
        // JobChanged 可能来自后台线程
        Application.Current?.Dispatcher.BeginInvoke(async () => await PromptAsync(accountId, tenantId, claims));
    }

    private async Task PromptAsync(string accountId, string tenantId, string claims)
    {
        // 批量操作会连续失败多次，同一时间只提示一次
        if (_isPrompting)
        {
            return;
        }

        _isPrompting = true;
        try
        {
            // 设备码遮罩在主窗口上：等审批框等模态窗口关闭后再提示，否则遮罩点不到
            while (ComponentDispatcher.IsThreadModal)
            {
                await Task.Delay(300);
            }

            var account = (await _directory.GetAccountsAsync())
                .FirstOrDefault(a => string.Equals(a.AccountId, accountId, StringComparison.Ordinal));
            if (account is null || !ConfirmDialog.Show(
                    "需要验证身份",
                    $"Azure 要求账户 {account.Username} 完成多重身份验证后才能执行此操作。验证完成后，请重新提交刚才的操作。",
                    "验证身份"))
            {
                return;
            }

            var succeeded = account.ProviderType == AuthenticationProviderType.EmbeddedAzureCli
                ? await _signIn.RunReauthenticationAsync(account, tenantId, claims)
                : await ReauthenticateInBrowserAsync(account, tenantId, claims);
            if (succeeded)
            {
                ConfirmDialog.Show("身份验证完成", "请重新提交刚才的操作。", "知道了");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reauthentication failed");
            ConfirmDialog.Show("验证身份失败", ex.Message, "知道了");
        }
        finally
        {
            _isPrompting = false;
        }
    }

    private async Task<bool> ReauthenticateInBrowserAsync(CloudAccount account, string tenantId, string claims)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            await _directory.ReauthenticateAsync(account, tenantId, claims, _ => { }, timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
