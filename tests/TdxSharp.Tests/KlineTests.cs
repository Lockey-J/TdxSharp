using System.Buffers.Binary;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>K线请求/解码测试（对照 Go: model_kline.go）</summary>
public class KlineMessageTests
{
    [Fact]
    public void Frame_应与Go注释样例一致()
    {
        // Go model_kline.go 注释 Data: 00 00 303030303031 04 00 0100 a401 a401 00000000000000000000
        // category=4(Day2) start=0x01a4=420 count=420
        var frame = KlineMessage.Frame(KlineType.Day2, "sz000001", 0x01A4, 0x01A4);
        var data = frame.Data;
        Assert.Equal(0x00, data[0]);                       // 市场号 SZ
        Assert.Equal("000001", System.Text.Encoding.ASCII.GetString(data, 2, 6));
        Assert.Equal(KlineType.Day2, data[8]);
        Assert.Equal(0x01A4, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12, 2)));
        Assert.Equal(0x01A4, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(14, 2)));
        // Go: make([]byte, 20+len(code)) → 26 字节（头 8 + 代码 6 + 2+2+2+2+尾部 6+...）
        Assert.Equal(26, data.Length);
        Assert.Equal(Consts.TypeKline, frame.Type);
    }

    [Fact]
    public void Frame_超过800应抛异常()
    {
        Assert.Throws<ArgumentException>(() =>
            KlineMessage.Frame(KlineType.Day, "sz000001", 0, 801));
    }

    [Fact]
    public void GetTime_日线_yyyymmdd_取1500()
    {
        var bs = BitConverter.GetBytes(20240102u);
        var time = KlineMessage.GetTime(bs, KlineType.Day);
        Assert.Equal(new DateTime(2024, 1, 2, 15, 0, 0), time);
    }

    [Fact]
    public void GetTime_日内周期_压缩日期与分钟()
    {
        // 构造 2024-01-02 09:35：
        // yearMonthDay = ((2024-2004)<<11) | (month*100+day) = 20<<11 | 102 = 40960+102 = 41062
        var yearMonthDay = (ushort)((2024 - 2004) << 11 | (1 * 100 + 2));
        var hourMinute = (ushort)(9 * 60 + 35);
        var bs = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(bs.AsSpan(0, 2), yearMonthDay);
        BinaryPrimitives.WriteUInt16LittleEndian(bs.AsSpan(2, 2), hourMinute);
        var time = KlineMessage.GetTime(bs, KlineType.K5Minute);
        Assert.Equal(new DateTime(2024, 1, 2, 9, 35, 0), time);
    }

    [Fact]
    public void Decode_日线两根_厘差累加()
    {
        // 构造 2 根日 K：每根 4 日期 + 4 变长价格 + 4 量(float32) + 4 额(float32) = 16 字节
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)2); // Count
            // 第 1 根：20240102，open=0(差值), close=1000厘, high=1200, low=800（相对基准累加）
            w.Write(BitConverter.GetBytes(20240102u));
            w.Write((byte)0x00); // open 差值 0
            w.Write((byte)0xE8); w.Write((byte)0x07); // close 1000（变长两字节：0x68|0x80 → 见下）
            w.Flush();
        }
        // 变长整数构造复杂，改用简化方式：单字节且值位≤63 直接写入
        // 重写：open=0, close=62, high=32, low=18 → 价格 = 累计厘/1000
        var ms2 = new MemoryStream();
        using (var w = new BinaryWriter(ms2))
        {
            w.Write((ushort)2);
            // 第 1 根
            w.Write(BitConverter.GetBytes(20240102u));
            w.Write((byte)0x00);                                   // open +0
            w.Write((byte)0x3E);                                   // close +62
            w.Write((byte)0x20);                                   // high +32
            w.Write((byte)0x12);                                   // low +18
            w.Write(BitConverter.GetBytes(12345f));                // volume
            w.Write(BitConverter.GetBytes(6789.5f));               // amount
            // 第 2 根：20240103，open +0，close +0，high +1，low -1（负数 0x40|0x01=0x41）
            w.Write(BitConverter.GetBytes(20240103u));
            w.Write((byte)0x00);
            w.Write((byte)0x00);
            w.Write((byte)0x01);
            w.Write((byte)0x41);                                   // -1
            w.Write(BitConverter.GetBytes(100f));
            w.Write(BitConverter.GetBytes(999f));
        }
        var c = new KlineCache { Type = KlineType.Day, Kind = Kind.Stock, Code = "sz000001" };
        var resp = KlineMessage.Decode(ms2.ToArray(), c);

        Assert.Equal(2, resp.Count);
        var k1 = resp.List[0];
        Assert.Equal(0.0, k1.Last);                                // 无前一根，昨收 0
        Assert.Equal(0.0, k1.Open);                                // (0+0)/1000
        Assert.Equal(0.062, k1.Close, 6);                          // (0+0+62)/1000
        // Go 公式：High = (open+last+high差)/1000，各字段独立相对昨收差值，非叠加 close
        Assert.Equal(0.032, k1.High, 6);                           // (0+0+32)/1000
        Assert.Equal(0.018, k1.Low, 6);                            // (0+0+18)/1000
        Assert.Equal(12345, k1.Volume);                            // 日线不除 100
        Assert.Equal(6789.5, k1.Amount, 3);
        Assert.Equal(new DateTime(2024, 1, 2, 15, 0, 0), k1.Time);

        // 第 2 根：last = 0+0+62 = 62 厘
        var k2 = resp.List[1];
        Assert.Equal(0.062, k2.Last, 6);                           // 昨收 = 62/1000
        Assert.Equal(0.062, k2.Open, 6);                           // 62+0
        Assert.Equal(0.062, k2.Close, 6);                          // 62+0+0
        Assert.Equal(0.063, k2.High, 6);                           // 62+0+1
        Assert.Equal(0.061, k2.Low, 6);                            // 62+0-1
    }

    [Fact]
    public void Decode_指数带涨跌家数()
    {
        // 1 根指数日 K：16 + 4 = 20 字节
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)1);
            w.Write(BitConverter.GetBytes(20240102u));
            w.Write((byte)0x32);                                   // open +50
            w.Write((byte)0x32);                                   // close +50
            w.Write((byte)0x32);                                   // high +50
            w.Write((byte)0x32);                                   // low +50
            w.Write(BitConverter.GetBytes(1000f));                // volume
            w.Write(BitConverter.GetBytes(2000f));                // amount
            w.Write((ushort)1234);                                 // 上涨家数
            w.Write((ushort)567);                                  // 下跌家数
        }
        var c = new KlineCache { Type = KlineType.Day, Kind = Kind.Index, Code = "sh000001", IsIndex = true };
        var resp = KlineMessage.Decode(ms.ToArray(), c);

        var k = resp.List[0];
        Assert.Equal(1234, k.UpCount);
        Assert.Equal(567, k.DownCount);
        // 指数 volume × 100
        Assert.Equal(100000, k.Volume);
    }

    [Fact]
    public void Decode_分钟量除以100()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)1);
            // 分钟周期：日期 2 字节 + 分钟 2 字节
            var yearMonthDay = (ushort)((2024 - 2004) << 11 | (1 * 100 + 2));
            w.Write(yearMonthDay);
            w.Write((ushort)(9 * 60 + 30));
            w.Write((byte)0x32); w.Write((byte)0x32); w.Write((byte)0x32); w.Write((byte)0x32);
            w.Write(BitConverter.GetBytes(500f));                 // wire volume 500 → /100 = 5
            w.Write(BitConverter.GetBytes(100f));
        }
        var c = new KlineCache { Type = KlineType.K5Minute, Kind = Kind.Stock, Code = "sz000001" };
        var resp = KlineMessage.Decode(ms.ToArray(), c);
        Assert.Equal(5, resp.List[0].Volume);
        Assert.Equal(new DateTime(2024, 1, 2, 9, 30, 0), resp.List[0].Time);
    }

    [Fact]
    public void Kline_涨跌幅()
    {
        var k = new Kline { Last = 10.0, Close = 10.5 };
        Assert.Equal(0.5, k.RisePrice());
        Assert.Equal((0.05, true), k.RiseRate());

        var k2 = new Kline { Open = 10.0, Close = 10.2 }; // 无昨收
        Assert.Equal(0.02, k2.RiseRate().Rate, 10);
        Assert.True(k2.RiseRate().Available);

        var k3 = new Kline(); // 全 0 不可计算
        Assert.False(k3.RiseRate().Available);
    }
}
