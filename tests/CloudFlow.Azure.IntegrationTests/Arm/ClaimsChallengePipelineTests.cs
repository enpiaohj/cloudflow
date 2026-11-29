using System.Net;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;
using CloudFlow.Azure.Arm;
using CloudFlow.Azure.Identity;
using CloudFlow.Core.Errors;
using CloudFlow.Core.Identity;
using Xunit;

namespace CloudFlow.Azure.IntegrationTests.Arm;

/// <summary>让请求走完整的 ARM SDK 管道（含认证与重试策略），只替换传输层。</summary>
public sealed class ClaimsChallengePipelineTests
{
    private sealed class ChallengeHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"code":"RequestDisallowedByAzure","message":"MFA"}}""")
            };
            response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                "Bearer realm=\"\", error=\"insufficient_claims\", claims=\"eyJhY2Nlc3NfdG9rZW4iOnt9fQ==\"");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task 写请求遇到质询_抛出可读错误并记录质询()
    {
        var handler = new ChallengeHandler();
        var store = new ClaimsChallengeStore();
        var context = new CloudCredentialContext
        {
            AccountId = "account",
            TenantId = "tenant",
            SubscriptionId = "00000000-0000-0000-0000-000000000000",
            ProviderType = AuthenticationProviderType.EmbeddedAzureCli
        };
        var options = new ArmClientOptions { Transport = new HttpClientTransport(handler) };
        options.AddPolicy(new ClaimsChallengePolicy(store, context), HttpPipelinePosition.PerRetry);
        var token = new CloudAccessToken { AcquireAsync = (_, _) => Task.FromResult("fake") };
        var client = new ArmClient(new CallbackTokenCredential(token), null, options);
        var vm = client.GetGenericResource(new ResourceIdentifier(
            "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm"));

        var error = await Assert.ThrowsAsync<CloudFlowException>(
            () => vm.DeleteAsync(global::Azure.WaitUntil.Completed));

        Assert.Equal(CloudFlowErrorCode.ReauthenticationRequired, error.Code);
        Assert.Equal(ClaimsChallenge.RequiredMessage, error.Message);
        Assert.True(store.TryTake("account", "tenant", out _));
        Assert.Equal(1, handler.Calls);
    }
}
