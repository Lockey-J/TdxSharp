using System.Buffers.Binary;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>集合竞价测试（对照 Go: model_call_auction.go）</summary>
public class CallAuctionTests
{
    [Fact]
    public void Frame_数据域结构()
    {
        var frame = CallAuctionMessage.Frame("sz000001");
        Assert.Equal(Consts.TypeCallAuction, frame.Type);
        Assert.Equal(0x00, frame.Data[0]);
        Assert.Equal("000001", System.Text.Encoding.ASCII.GetString(frame.Data, 2, 6));
        // 0x03 在固定尾的第 5 字节（数据域 [12]），0xF4/0x01 在尾 [16]/[17]
        Assert.Equal(0x03, frame.Data[12]);
        Assert.Equal(0xF4, frame.Data[24]);
        Assert.Equal(0x01, frame.Data[25]);
        Assert.Equal(28, frame.Data.Length); // 2(市场+0) + 6(代码) + 20(固定尾)
    }

    [Fact]
    public void Decode_单条记录_正负未匹配量()
    {
        // 单条 16 字节：分钟(2) + 价格f32(4) + 匹配量u32(4) + 未匹配i32(4) + 未知(1) + 秒(1)
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)1);
            w.Write((ushort)570);                          // 09:30
            w.Write(10.5f);                                // 价格
            w.Write(1234u);                                // 匹配量
            w.Write(109912u);                              // 未匹配量（正值=买盘，超 int16 范围）
            w.Write((byte)0x00);                           // 未知
            w.Write((byte)15);                             // 秒
        }
        var resp = CallAuctionMessage.Decode(ms.ToArray());

        Assert.Equal(1, resp.Count);
        var a = resp.List[0];
        Assert.Equal(10.5, a.Price, 6);
        Assert.Equal(1234, a.Match);
        Assert.Equal(109912, a.Unmatched);                 // 4 字节完整读取，不截断
        Assert.Equal(1, a.Flag);                           // 正值=买盘
        Assert.Equal(new DateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day, 9, 30, 15), a.Time);
    }

    [Fact]
    public void Decode_负未匹配量_卖盘()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)1);
            w.Write((ushort)570);
            w.Write(10.5f);
            w.Write(100u);
            w.Write(unchecked((uint)-500));                // 负值=卖盘
            w.Write((byte)0x00);
            w.Write((byte)0);
        }
        var resp = CallAuctionMessage.Decode(ms.ToArray());
        Assert.Equal(500, resp.List[0].Unmatched);         // 已取绝对值
        Assert.Equal(-1, resp.List[0].Flag);
    }
}

/// <summary>股本变迁与复权测试（对照 Go: model_gbbq.go）</summary>
public class GbbqTests
{
    [Fact]
    public void Frame_数据域结构()
    {
        var frame = GbbqMessage.Frame("sh600000");
        Assert.Equal(Consts.TypeGbbq, frame.Type);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x01 }, frame.Data[0..3]); // 0x01,0x00 + SH 市场号
        Assert.Equal("600000", System.Text.Encoding.ASCII.GetString(frame.Data, 3, 6));
        Assert.Equal(9, frame.Data.Length);
    }

    private static byte[] BuildGbbqRecord(byte market, string code, uint date, byte category,
        float c1, float c2, float c3, float c4)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((byte)market);
            w.Write(System.Text.Encoding.ASCII.GetBytes(code)); // 6 字节
            w.Write((byte)0);                                   // [7] 占位
            w.Write(BitConverter.GetBytes(date));               // [8-12] yyyymmdd
            w.Write((byte)category);                            // [12]
            w.Write(c1); w.Write(c2); w.Write(c3); w.Write(c4); // 16 字节 body
        }
        return ms.ToArray();
    }

    [Fact]
    public void Decode_除权除息与股本事件()
    {
        var head = new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00 }; // 前 9 字节未知 + count(2) 在 [9-11]
        var countBytes = BitConverter.GetBytes((ushort)2);
        var record1 = BuildGbbqRecord(0, "000001", 20240601, GbbqCategory.XrxD, 0.5f, 0f, 1f, 0f);
        var record2 = BuildGbbqRecord(0, "000001", 20240101, GbbqCategory.GuBenBianHua, 100f, 500f, 200f, 800f);
        var bs = head.Take(9).Concat(countBytes).Concat(record1).Concat(record2).ToArray();

        var resp = GbbqMessage.Decode(bs);

        Assert.Equal(2, resp.Count);
        var g1 = resp.List[0];
        Assert.Equal("sz000001", g1.Code);
        Assert.Equal(new DateTime(2024, 6, 1, 15, 0, 0), g1.Time);
        Assert.True(g1.IsXRXD());
        Assert.Equal(0.5, g1.C1, 6); // 分红
        var xr = g1.XrxD();
        Assert.Equal(0.5, xr.Fenhong);
        Assert.Equal(1.0, xr.Songzhuangu);
        // 除权参考价：10 元 10 股分 0.5 元 + 10 股送 1 股 → (10*10-0.5+0)/(10+1) = 9.045
        Assert.Equal((10 * 10 - 0.5) / 11, xr.Pre(10), 6);

        var g2 = resp.List[1];
        Assert.False(g2.IsXRXD());
        Assert.True(g2.IsEquity());
        var eq = g2.Equity();
        Assert.Equal(2000000, eq.Float);  // 200 万股 × 1e4（float32*1e4 万股→股）
        Assert.Equal(8000000, eq.Total);
    }

    [Fact]
    public void Factors_单次分红_仿射系数()
    {
        // 只有一次除权：10 股分 5 元 → m=1, c=0.5
        var events = new List<XrxD>
        {
            new() { Time = new DateTime(2024, 6, 1, 15, 0, 0), Fenhong = 5.0 },
        };
        var ks = new List<Kline>
        {
            new() { Time = new DateTime(2024, 5, 31, 15, 0, 0), Close = 10.0, Last = 9.8 },
            new() { Time = new DateTime(2024, 6, 3, 15, 0, 0), Close = 9.5, Last = 9.5 }, // 除权日后
        };
        var fs = FactorCalculator.Factors(XrxDs.Pre(events, ks));

        // 最新日锚定 A=1,B=0
        var fLatest = fs[1];
        Assert.Equal(1.0, fLatest.QfqMul, 12);
        Assert.Equal(0.0, fLatest.QfqAdd, 12);
        // 除权日之前：A=1/1=1, B=0-1*0.5=-0.5
        var fEarly = fs[0];
        Assert.Equal(1.0, fEarly.QfqMul, 12);
        Assert.Equal(-0.5, fEarly.QfqAdd, 12);
        // 前复权价：10.0 → 9.5（除权参考价）
        Assert.Equal(9.5, fEarly.QfqPrice(10.0), 6);
        // HFQ 锚定最早日 (a0=1, b0=-0.5)：hfq = raw + 0.5
        Assert.Equal(1.0, fLatest.HfqMul, 12);
        Assert.Equal(0.5, fLatest.HfqAdd, 12);
        Assert.Equal(10.0, fLatest.HfqPrice(9.5), 6); // 9.5+0.5 = 10.0 回到未复权
    }

    [Fact]
    public void Factors_送股_比例缩放()
    {
        // 10 送 10：m=2, c=0 → 除权前价格减半
        var events = new List<XrxD>
        {
            new() { Time = new DateTime(2024, 6, 1, 15, 0, 0), Songzhuangu = 10.0 },
        };
        var ks = new List<Kline>
        {
            new() { Time = new DateTime(2024, 5, 31, 15, 0, 0), Close = 20.0 },
            new() { Time = new DateTime(2024, 6, 3, 15, 0, 0), Close = 10.0 },
        };
        var fs = FactorCalculator.Factors(XrxDs.Pre(events, ks));

        Assert.Equal(0.5, fs[0].QfqMul, 12);
        Assert.Equal(0.0, fs[0].QfqAdd, 12);
        Assert.Equal(10.0, fs[0].QfqPrice(20.0), 6); // 20 → 10
    }

    [Fact]
    public void Factors_未来事件不施加()
    {
        // 已公告但 ex-day 在最新交易日之后的分红不能影响历史复权
        var events = new List<XrxD>
        {
            new() { Time = new DateTime(2024, 12, 1, 15, 0, 0), Fenhong = 5.0 }, // 未来
        };
        var ks = new List<Kline>
        {
            new() { Time = new DateTime(2024, 5, 31, 15, 0, 0), Close = 10.0 },
            new() { Time = new DateTime(2024, 6, 3, 15, 0, 0), Close = 10.0 },
        };
        var fs = FactorCalculator.Factors(XrxDs.Pre(events, ks));

        Assert.All(fs, f =>
        {
            Assert.Equal(1.0, f.QfqMul, 12);
            Assert.Equal(0.0, f.QfqAdd, 12);
        });
    }

    [Fact]
    public void Factors_停牌缺口内多事件复合()
    {
        // 停牌区间 6/1~6/5，两个事件都落在缺口内（6/2 分红、6/4 送股），K 线无 6/2-6/4
        var events = new List<XrxD>
        {
            new() { Time = new DateTime(2024, 6, 2, 15, 0, 0), Fenhong = 5.0 },   // m=1, c=0.5
            new() { Time = new DateTime(2024, 6, 4, 15, 0, 0), Songzhuangu = 10.0 }, // m=2, c=0
        };
        var ks = new List<Kline>
        {
            new() { Time = new DateTime(2024, 5, 31, 15, 0, 0), Close = 20.0 },
            new() { Time = new DateTime(2024, 6, 6, 15, 0, 0), Close = 10.0 },
        };
        var fs = FactorCalculator.Factors(XrxDs.Pre(events, ks));

        // 最新日 A=1,B=0；复合两事件：A = 1/2 = 0.5，B = 0 - 0.5*0.5 = -0.25
        var fEarly = fs[0];
        Assert.Equal(0.5, fEarly.QfqMul, 12);
        Assert.Equal(-0.25, fEarly.QfqAdd, 12);
        Assert.Equal(10.0 - 0.25, fEarly.QfqPrice(20.0), 6); // 20*0.5-0.25 = 9.75
    }

    [Fact]
    public void ApplyQfq_按日期对齐复权()
    {
        var events = new List<XrxD>
        {
            new() { Time = new DateTime(2024, 6, 1, 15, 0, 0), Fenhong = 5.0 },
        };
        var ks = new List<Kline>
        {
            new() { Time = new DateTime(2024, 5, 31, 15, 0, 0), Open = 10.0, High = 10.5, Low = 9.8, Close = 10.0, Last = 9.8, Volume = 1000, Amount = 10000 },
            new() { Time = new DateTime(2024, 6, 3, 15, 0, 0), Open = 9.5, High = 9.6, Low = 9.4, Close = 9.5, Last = 9.5, Volume = 2000, Amount = 19000 },
        };
        var fs = FactorCalculator.Factors(XrxDs.Pre(events, ks));
        var qfq = FactorCalculator.ApplyQfq(ks, fs);

        // 除权日前：整体 -0.5 元
        Assert.Equal(9.5, qfq[0].Close, 6);
        Assert.Equal(9.5, qfq[0].Open, 6);
        Assert.Equal(9.3, qfq[0].Last, 6);
        // 成交量/额不变
        Assert.Equal(1000, qfq[0].Volume);
        Assert.Equal(10000, qfq[0].Amount);
        // 除权日后：不变
        Assert.Equal(9.5, qfq[1].Close, 6);

        // 后复权：锚定最早日 (a0=1,b0=-0.5)，hfq = raw + 0.5
        var hfq = FactorCalculator.ApplyHfq(ks, fs);
        // 最早日本身是锚点：系数 (1,0)，价格不变
        Assert.Equal(10.0, hfq[0].Close, 6);
        // 除权日之后：9.5+0.5 = 10.0 回到除权前口径
        Assert.Equal(10.0, hfq[1].Close, 6);
    }
}
