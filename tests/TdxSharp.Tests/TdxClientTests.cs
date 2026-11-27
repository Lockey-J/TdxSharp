using TdxSharp;
using TdxSharp.Protocol;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>统一客户端路由测试</summary>
public class TdxClientTests
{
    [Theory]
    [InlineData("sz000001", false)]
    [InlineData("sh600519", false)]
    [InlineData("000001", false)]
    [InlineData("bj920001", false)]
    [InlineData("hk00700", true)]
    [InlineData("HK00700", true)]
    [InlineData("cffIF2609", true)]
    [InlineData("IF2609.CFF", true)]
    [InlineData("00700.HK", true)]
    [InlineData("usAAPL", true)]
    public void IsExtendedCode_市场路由判断(string code, bool expected)
    {
        Assert.Equal(expected, TdxClient.IsExtendedCode(code));
    }

    [Theory]
    [InlineData("cffIF2609", 8, "IF2609")]
    [InlineData("hk00700", 31, "00700")]
    [InlineData("dceA2609", 4, "A2609")]
    [InlineData("shfCU2608", 113, "CU2608")]
    [InlineData("czcTA2609", 3, "TA2609")]
    public void SplitExCode_扩展代码拆分(string code, int market, string body)
    {
        var (m, c) = TdxClient.SplitExCode(code);
        Assert.Equal(market, m);
        Assert.Equal(body, c);
    }

    [Fact]
    public void TdxClient_懒连接_不查询不联网()
    {
        using var client = new TdxClient();
        Assert.False(client.StandardReady);
        Assert.False(client.ExtendedReady);
    }
}
