using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>市场识别与代码解析测试（对照 Go: protocol/market/market_test.go、code.go 号段规则）</summary>
public class MarketTests
{
    [Theory]
    [InlineData("000001", "sz000001")] // 平安银行（股票优先）
    [InlineData("600000", "sh600000")] // 浦发银行
    [InlineData("920001", "bj920001")] // 北交所
    [InlineData("000300", "sz000300")] // Go 号段规则：000 开头先命中深市股票，忠实移植
    [InlineData("000016", "sz000016")] // 同上，Go 规则如此
    [InlineData("399001", "sz399001")] // 深证成指
    [InlineData("899100", "bj899100")] // 北证 50
    [InlineData("880741", "sh880741")] // 板块指数归上海
    [InlineData("110059", "sh110059")] // 沪市可转债
    [InlineData("123456", "sz123456")] // 深市可转债
    [InlineData("159558", "sz159558")] // 深市 ETF
    [InlineData("510300", "sh510300")] // 沪市 ETF
    public void AddPrefix_号段自动识别(string code, string expected)
    {
        Assert.Equal(expected, Market.AddPrefix(code));
    }

    [Theory]
    [InlineData("sz000001", Exchange.SZ, "000001")]
    [InlineData("sh600519", Exchange.SH, "600519")]
    [InlineData("600000.SH", Exchange.SH, "600000")]
    [InlineData("000001.SZ", Exchange.SZ, "000001")]
    [InlineData("00700", Exchange.HK, "00700")]
    [InlineData("hk00700", Exchange.HK, "00700")]
    [InlineData("AAPL", Exchange.US, "AAPL")]
    [InlineData("usbrk.b", Exchange.US, "BRK.B")]
    [InlineData("上海600000", Exchange.SH, "600000")]
    public void ParseInstrument_多种形式(string code, Exchange ex, string body)
    {
        var i = Market.ParseInstrument(code);
        Assert.Equal(ex, i.Exchange);
        Assert.Equal(body, i.Code);
    }

    [Theory]
    [InlineData("IF2609")]        // 期货需显式前缀
    [InlineData("sh")]            // 不能单独用交易所前缀
    public void ParseInstrument_非法代码应抛异常(string code)
    {
        Assert.ThrowsAny<FormatException>(() => Market.ParseInstrument(code));
    }

    [Fact]
    public void ParseInstrument_美股整体解析()
    {
        // Go 注释：美股代码 SHOP 不以 "sh"+"OP" 拆分，整体按美股解析
        var i = Market.ParseInstrument("SHOP");
        Assert.Equal(Exchange.US, i.Exchange);
        Assert.Equal("SHOP", i.Code);
    }

    [Theory]
    [InlineData("sz000001", true)]
    [InlineData("sh600519", true)]
    [InlineData("sz159558", false)] // ETF
    [InlineData("sh000001", false)] // 指数
    public void IsStock_分类(string code, bool expected)
    {
        Assert.Equal(expected, Market.IsStock(code));
    }

    [Fact]
    public void IsETF_与IsIndex()
    {
        Assert.True(Market.IsETF("sz159558"));
        Assert.True(Market.IsETF("sh510300"));
        Assert.False(Market.IsETF("sz000001"));
        Assert.True(Market.IsIndex("sh000001"));
        Assert.True(Market.IsIndex("sz399001"));
        Assert.True(Market.IsIndex("sh880741")); // 板块指数
        Assert.False(Market.IsIndex("sz000001"));
    }

    [Fact]
    public void IsConvertibleBond()
    {
        Assert.True(Market.IsConvertibleBond("sh110059"));
        Assert.True(Market.IsConvertibleBond("sz123456"));
        Assert.False(Market.IsConvertibleBond("sz000001"));
    }
}

/// <summary>报文模型测试（对照 Go: model_quote_test.go、model_connect.go、model_count.go、model_code.go）</summary>
public class MessageTests
{
    [Fact]
    public void ConnectFrame_应与Go原版一致()
    {
        // 对照 Go: TestFrameBytes 期望 "0c0100000001030003000d0001"
        var frame = Message.Connect();
        frame.MsgId = 1;
        Assert.Equal("0c0100000001030003000d0001",
            Convert.ToHexString(frame.ToBytes()).ToLowerInvariant());
    }

    [Fact]
    public void HeartFrame_无数据域()
    {
        var frame = Message.Heart();
        Assert.Equal(Consts.TypeHeart, frame.Type);
        Assert.Equal(12, frame.ToBytes().Length);
    }

    [Fact]
    public void CountFrame_应与Go注释样例一致()
    {
        // Go 注释: 0c0200000001080008004e04000075c73301
        var frame = Message.Count(Exchange.SZ);
        frame.MsgId = 2;
        var hex = Convert.ToHexString(frame.ToBytes()).ToLowerInvariant();
        Assert.Equal("0c0200000001080008004e04000075c73301", hex);
    }

    [Fact]
    public void DecodeCount_小端数量()
    {
        var resp = Message.DecodeCount(new byte[] { 0x32, 0x0B, 0x00 });
        Assert.Equal(0x0B32, resp.Count);
    }

    [Fact]
    public void DecodeCode_解析代码表条目()
    {
        // 手工构造：数量 1 + 一条 29 字节记录
        var record = new byte[29];
        System.Text.Encoding.ASCII.GetBytes("000001").CopyTo(record, 0);
        // Multiple 0x64=100
        record[6] = 0x64;
        // Name GBK "平安银行"（4 个汉字 8 字节）
        Endian.Gbk.GetBytes("平安银行").CopyTo(record, 8);
        record[20] = 2; // Decimal
        // LastPrice float32
        BitConverter.GetBytes(10.5f).CopyTo(record, 21);

        var bs = new byte[] { 0x01, 0x00 }.Concat(record).ToArray();
        var resp = Message.DecodeCode(bs);

        Assert.Equal(1, resp.Count);
        var c = resp.List[0];
        Assert.Equal("000001", c.Symbol);
        Assert.Equal("平安银行", c.Name);
        Assert.Equal((ushort)100, c.Multiple);
        Assert.Equal((sbyte)2, c.Decimal);
        Assert.Equal(10.5, c.LastPrice);
        Assert.Equal("000001(平安银行)", c.ToString());
    }

    [Fact]
    public void QuoteFrame_应与Go注释样例一致()
    {
        // Go model_quote_test.go 注释:
        // 0c0000000001130013003e050500000000000000010000303030303031
        var frame = QuoteMessage.Quote("sz000001");
        var hex = Convert.ToHexString(frame.ToBytes()).ToLowerInvariant();
        Assert.Equal("0c0000000001130013003e050500000000000000010000303030303031", hex);
    }

    [Fact]
    public void QuoteFrame_多只股票()
    {
        var frame = QuoteMessage.Quote("sz000001", "sh600008");
        // 数据域: 8 固定 + 2 数量 + 7*2 = 24
        Assert.Equal(24, frame.Data.Length);
        Assert.Equal(Consts.TypeQuote, frame.Type);
        Assert.Equal(0x00, frame.Data[10]); // 第二只股票市场号 = SH(1)? 第一只是 SZ(0)
        Assert.Equal(0x01, frame.Data[17]); // sh600008 市场号 1
        Assert.Equal("600008", System.Text.Encoding.ASCII.GetString(frame.Data, 18, 6));
    }

    [Fact]
    public void DecodeQuote_数量声明与实际不符应报错()
    {
        // 声明 2 条报价但只有 1 条的前缀，应报错
        var bs = new byte[] { 0x36, 0x01, 0x02, 0x00, 0x00, 0x30, 0x30, 0x30, 0x30, 0x30, 0x31 };
        Assert.ThrowsAny<Exception>(() => QuoteMessage.DecodeQuote(bs));
    }

    [Fact]
    public void DecodeQuote_空列表()
    {
        var bs = new byte[] { 0x36, 0x01, 0x00, 0x00 };
        var resp = QuoteMessage.DecodeQuote(bs);
        Assert.Empty(resp);
    }
}
