using System.Text;
using CloudFlow.Core.Identity;
using Xunit;

namespace CloudFlow.Azure.IntegrationTests.Arm;

public sealed class ClaimsChallengeTests
{
    private const string Json = """{"access_token":{"acrs":{"essential":true,"values":["p1"]}}}""";
    private static readonly string Encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(Json));

    [Fact]
    public void 解析_Azure的MFA质询()
    {
        var header = $"Bearer realm=\"\", error=\"insufficient_claims\", claims=\"{Encoded}\"";

        Assert.True(ClaimsChallenge.TryParse(header, out var claims));
        Assert.Equal(Json, ClaimsChallenge.Decode(claims));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer error=\"invalid_token\"")]
    [InlineData("Bearer error=\"insufficient_claims\"")]
    [InlineData("Bearer error=\"insufficient_claims\", claims=\"a&calc.exe\"")]
    [InlineData("Bearer error=\"insufficient_claims\", claims=\"aGVsbG8=\"")]
    public void 解析_拒绝无关或不合法的内容(string? header) =>
        Assert.False(ClaimsChallenge.TryParse(header, out _));

    [Fact]
    public void 质询_按账户与租户隔离且只取一次()
    {
        var store = new ClaimsChallengeStore();
        store.Report("a", "t", Encoded);

        Assert.False(store.TryTake("b", "t", out _));
        Assert.False(store.TryTake("a", "other", out _));
        Assert.True(store.TryTake("a", "t", out var claims));
        Assert.Equal(Encoded, claims);
        Assert.False(store.TryTake("a", "t", out _));
    }
}
