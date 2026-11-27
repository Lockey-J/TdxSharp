using System.Buffers.Binary;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>分时图测试（对照 Go: model_minute.go）</summary>
public class MinuteTests
{
    [Fact]
    public void Frame_数据域结构()
    {
        var frame = MinuteMessage.Frame("sz000001");
        Assert.Equal(Consts.TypeMinute, frame.Type);
        Assert.Equal(0x00, frame.Data[0]); // SZ 市场号
        Assert.Equal("000001", System.Text.Encoding.ASCII.GetString(frame.Data, 2, 6));
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, frame.Data[8..12]);
        Assert.Equal(12, frame.Data.Length);
    }

    [Fact]
    public void Decode_三条记录_时间从0900起步()
    {
        // 变长单字节 ≤63 为正数：0x32=50 → 0.05 元
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)3);         // Count
            w.Write((uint)0);           // 2-6 字节未知
            for (int i = 0; i < 3; i++)
            {
                w.Write((byte)(0x32 + i)); // 价格厘
                w.Write((byte)0x00);       // 未知
                w.Write((byte)0x33);       // 数量 51
            }
        }
        var resp = MinuteMessage.Decode(ms.ToArray());

        Assert.Equal(3, resp.Count);
        Assert.Equal(0.05, resp.List[0].Price, 6);
        Assert.Equal(51, resp.List[0].Number);
        Assert.Equal("09:00", resp.List[0].Time); // Go 行为：从 09:00 起步
        Assert.Equal("09:01", resp.List[1].Time);
        Assert.Equal(0.052, resp.List[2].Price, 6);
    }

    [Fact]
    public void Decode_第121条跳过午休()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)121);
            w.Write((uint)0);
            for (int i = 0; i < 121; i++)
            {
                w.Write((byte)0x01);
                w.Write((byte)0x00);
                w.Write((byte)0x01);
            }
        }
        var resp = MinuteMessage.Decode(ms.ToArray());
        Assert.Equal("10:59", resp.List[119].Time);
        Assert.Equal("13:00", resp.List[120].Time);
    }
}

/// <summary>分笔成交测试（对照 Go: model_trade.go）</summary>
public class TradeTests
{
    [Fact]
    public void Frame_数据域结构()
    {
        var frame = TradeMessage.Frame("sh600519", 10, 20);
        Assert.Equal(Consts.TypeTrade, frame.Type);
        Assert.Equal(0x01, frame.Data[0]); // SH 市场号
        Assert.Equal("600519", System.Text.Encoding.ASCII.GetString(frame.Data, 2, 6));
        Assert.Equal(10, BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(8, 2)));
        Assert.Equal(20, BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(10, 2)));
    }

    /// <summary>构造实时分笔（5 字段）：字段顺序 price, vol, number, status, extra</summary>
    private static byte[] BuildRealtime(params (int clock, int price, int vol, int number, int status)[] items)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)items.Length);
            foreach (var (clock, price, vol, number, status) in items)
            {
                w.Write((ushort)clock);
                w.Write((byte)price);
                w.Write((byte)vol);
                w.Write((byte)number);  // values[2] → Number
                w.Write((byte)status);  // values[3] → Status
                w.Write((byte)0);       // values[4]
            }
        }
        return ms.ToArray();
    }

    /// <summary>构造历史分笔（4 字段）：price, vol, status, 第4字段（Go 未使用 → Number=0）</summary>
    private static byte[] BuildHistory(params (int clock, int price, int vol, int status)[] items)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)items.Length);
            foreach (var (clock, price, vol, status) in items)
            {
                w.Write((ushort)clock);
                w.Write((byte)price);
                w.Write((byte)vol);
                w.Write((byte)status);  // values[2] → Status
                w.Write((byte)0x07);    // values[3]，Go 历史分支不读取
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void Decode_实时分笔_价格分差累计()
    {
        // 价格差值单位是"分"：首条 50 分 = 0.5 元，次条 +10 分 = 0.6 元
        var bs = BuildRealtime(
            (570, 50, 62, 5, 0),   // 09:30 价格 0.5，量 62，单 5，买
            (571, 10, 32, 3, 1),   // 0.6 元，卖
            (572, 40, 10, 1, 2)    // +40 分 → 1.0 元，中性（90>63 需要变长编码，避开）
        );
        var c = new TradeCache { Date = "20240102", Code = "sz000001" };
        var resp = TradeMessage.Decode(bs, c);

        Assert.Equal(3, resp.Count);
        var t1 = resp.List[0];
        Assert.Equal(new DateTime(2024, 1, 2, 9, 30, 0), t1.Time);
        Assert.Equal(0.5, t1.Price, 6);
        Assert.Equal(62, t1.Volume);
        Assert.Equal(5, t1.Number);   // values[2]
        Assert.Equal(0, t1.Status);   // values[3]
        Assert.True(t1.IsBuy());
        Assert.Equal(0.6, resp.List[1].Price, 6);
        Assert.Equal(1.0, resp.List[2].Price, 6);
        Assert.Equal(2, resp.List[2].Status);
    }

    [Fact]
    public void DecodeHistory_四字段_Number未使用()
    {
        // 完整响应结构：num(2) + 未知(4) + 记录（对照 Go historyTrade.Decode）
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)2);
            w.Write((uint)0);
            w.Write((ushort)570); w.Write((byte)50); w.Write((byte)10); w.Write((byte)0); w.Write((byte)7);
            w.Write((ushort)571); w.Write((byte)10); w.Write((byte)20); w.Write((byte)1); w.Write((byte)3);
        }
        var c = new TradeCache { Date = "20240102", Code = "sz000001" };
        var resp = HistoryTradeMessage.Decode(ms.ToArray(), c);

        Assert.Equal(2, resp.Count);
        Assert.Equal(0.5, resp.List[0].Price, 6);
        Assert.Equal(0, resp.List[0].Status);
        // Go 历史分支不赋值 Number（恒为 0），values[3] 被忽略
        Assert.Equal(0, resp.List[0].Number);
        Assert.Equal(1, resp.List[1].Status);
    }

    [Fact]
    public void Decode_无效时间应报错()
    {
        var bs = BuildRealtime((1500, 1, 1, 1, 1)); // 1500 ≥ 24*60
        var c = new TradeCache { Date = "20240102", Code = "sz000001" };
        Assert.ThrowsAny<Exception>(() => TradeMessage.Decode(bs, c));
    }

    [Fact]
    public void SideVolumes_买卖汇总()
    {
        var c = new TradeCache { Date = "20240102", Code = "sz000001" };
        var bs = BuildRealtime(
            (570, 50, 10, 1, 0),  // 买 10 手 = 1000 股
            (571, 10, 20, 1, 1),  // 卖 20 手 = 2000 股
            (572, 90, 5, 1, 2)    // 中性不计
        );
        var resp = TradeMessage.Decode(bs, c);
        var (sell, buy) = TradeMessage.SideVolumes(resp.List);
        Assert.Equal(2000, sell);
        Assert.Equal(1000, buy);
    }

    [Fact]
    public void Trade_Amount_按手换算()
    {
        var t = new Trade { Price = 10.0, Volume = 5, SharesPerLot = 100 };
        Assert.Equal(5000, t.Amount()); // 5 手 × 100 股 × 10 元
    }

    [Fact]
    public void MergeKline_多笔合并()
    {
        var trades = new List<Trade>
        {
            new() { Time = DateTime.Today.AddHours(9.5), Price = 10.0, Volume = 10, Number = 2 },
            new() { Time = DateTime.Today.AddHours(9.5).AddMinutes(0.4), Price = 10.5, Volume = 20, Number = 3 },
            new() { Time = DateTime.Today.AddHours(9.5).AddMinutes(0.8), Price = 9.8, Volume = 5, Number = 1 },
            new() { Time = DateTime.Today.AddHours(9.5).AddMinutes(1.0), Price = 0, Volume = 0 }, // 无效价跳过
        };
        var k = TradeMessage.MergeKline(trades, DateTime.Today.AddHours(9.5), 9.9);

        // 首笔覆盖 Open（Go first=0 分支），无有效笔时才保持 last
        Assert.Equal(10.0, k.Open);
        Assert.Equal(10.5, k.High);
        Assert.Equal(9.8, k.Low);
        Assert.Equal(9.8, k.Close);
        Assert.Equal(35, k.Volume);
        Assert.Equal(6, k.Order);
        // Amount = 10*1000 + 10.5*2000 + 9.8*500
        Assert.Equal(10000 + 21000 + 4900, k.Amount, 3);
    }

    [Fact]
    public void MergeKlines_按天分组合并241根()
    {
        var day = DateTime.Today;
        var trades = new List<Trade>
        {
            // 09:25 竞价（< 09:29 归入 09:30 竞价根）
            new() { Time = day.AddMinutes(9 * 60 + 25), Price = 10.0, Volume = 10, Number = 1 },
            // 09:30:00 → 分钟 570 → Go 规则归入 09:31 根
            new() { Time = day.AddMinutes(9 * 60 + 30), Price = 10.1, Volume = 5, Number = 1 },
            // 13:30 → 13:31 根（index 121+29=150）
            new() { Time = day.AddMinutes(13 * 60 + 30), Price = 10.2, Volume = 8, Number = 1 },
        };
        var ks = TradeMessage.MergeKlines(trades);

        Assert.Equal(241, ks.Count);
        // 09:30 竞价根：09:25 的竞价笔
        var first = ks[0];
        Assert.Equal(new DateTime(day.Year, day.Month, day.Day, 9, 30, 0), first.Time);
        Assert.Equal(10.0, first.Open);
        Assert.Equal(10.0, first.Close);
        Assert.Equal(10, first.Volume);
        // 09:31 根：09:30:00 的分笔
        var k31 = ks[1];
        Assert.Equal(10.1, k31.Open);
        Assert.Equal(5, k31.Volume);
        // 午休区间为空 K 线，close 沿用前值
        var lunch = ks[100]; // 11:30
        Assert.Equal(10.1, lunch.Close);
        // 13:31 根：13:01..15:00 从 index 121 起，13:31 = 121+30 = 151
        var k1331 = ks[151];
        Assert.Equal(10.2, k1331.Open);
        Assert.Equal(8, k1331.Volume);
    }
}

/// <summary>历史分时测试（对照 Go: model_history_minute.go + market/session.go）</summary>
public class HistoryMinuteTests
{
    [Fact]
    public void Frame_数据域结构()
    {
        var frame = HistoryMinuteMessage.Frame("20240102", "sz000001");
        Assert.Equal(Consts.TypeHistoryMinute, frame.Type);
        // 日期 uint32 LE：20240102 = 0x0135 2F 66? 直接验证字节
        var ymd = BitConverter.GetBytes(20240102u);
        Assert.Equal(ymd, frame.Data[0..4]);
        Assert.Equal(0x00, frame.Data[4]); // SZ 市场号
        Assert.Equal("000001", System.Text.Encoding.ASCII.GetString(frame.Data, 5, 6));
        Assert.Equal(11, frame.Data.Length);
    }

    [Fact]
    public void Decode_价格厘差累计_时段推导时间()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)3);     // Count
            w.Write((uint)0);       // 2-6 未知
            w.Write((byte)0x32); w.Write((byte)0x00); w.Write((byte)0x32); // +50 厘
            w.Write((byte)0x14); w.Write((byte)0x00); w.Write((byte)0x65); // +20 厘
            w.Write((byte)0x32); w.Write((byte)0x00); w.Write((byte)0x66); // +50 厘
        }
        var resp = HistoryMinuteMessage.Decode(ms.ToArray());

        Assert.Equal(3, resp.Count);
        // Domestic: Open=570 → 首根 09:31，09:32, 09:33
        Assert.Equal("09:31", resp.List[0].Time);
        Assert.Equal("09:32", resp.List[1].Time);
        Assert.Equal("09:33", resp.List[2].Time);
        // 价格累计：50/100=0.5, 70/100=0.7, 120/100=1.2（注意历史分时除以 100 而非 1000）
        Assert.Equal(0.5, resp.List[0].Price, 6);
        Assert.Equal(0.7, resp.List[1].Price, 6);
        Assert.Equal(1.2, resp.List[2].Price, 6);
        Assert.Equal(50, resp.List[0].Number);
    }

    [Fact]
    public void TradingSession_午休跳变()
    {
        var s = TradingSession.Domestic;
        // 上午 120 根：index 0 → 09:31, index 119 → 11:30
        Assert.Equal("09:31", s.HourMinute(0));
        Assert.Equal("11:30", s.HourMinute(119));
        // 下午首根 index 120 → 13:01
        Assert.Equal("13:01", s.HourMinute(120));
        Assert.Equal("15:00", s.HourMinute(239));
        // Go 原样：index 240 → 901 分钟 = 15:01，不报错
        Assert.Equal("15:01", s.HourMinute(240));
    }
}
