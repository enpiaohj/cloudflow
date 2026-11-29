using Azure.Core;
using Azure.Core.Pipeline;
using CloudFlow.Core.Errors;
using CloudFlow.Core.Identity;

namespace CloudFlow.Azure.Arm;

/// <summary>
/// 识别 ARM 的声明质询：记录下来供 UI 重新验证身份，并把整段 HTTP 转储换成一句可读错误。
/// 挂在 ArmClient 管道上，所有经工厂创建的客户端统一生效，各执行器无需逐个处理。
/// </summary>
public sealed class ClaimsChallengePolicy(
    ClaimsChallengeStore store, CloudCredentialContext context) : HttpPipelinePolicy
{
    public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        await ProcessNextAsync(message, pipeline).ConfigureAwait(false);
        Inspect(message);
    }

    public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        ProcessNext(message, pipeline);
        Inspect(message);
    }

    private void Inspect(HttpMessage message)
    {
        if (message.Response.Status != 401 ||
            !message.Response.Headers.TryGetValue("WWW-Authenticate", out var header) ||
            !ClaimsChallenge.TryParse(header, out var claims))
        {
            return;
        }

        store.Report(context.AccountId, context.TenantId, claims);
        throw new CloudFlowException(CloudFlowErrorCode.ReauthenticationRequired, ClaimsChallenge.RequiredMessage);
    }
}
