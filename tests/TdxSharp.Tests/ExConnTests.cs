using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using TdxSharp;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>扩展行情模型与连接测试（对照 Go: model_ex.go / conn_ex.go）</summary>
public class ExMessageTests
{
    [Fact]
    public void FrameSetup_80字节固定体()
    {
        var f = ExMessage.FrameSetup();
        Assert.Equal(ExConsts.TypeExSetup, f.Type);
        Assert.Equal(ExConsts.ExPrefix, f.Prefix); // 请求帧前缀 0x01
        Assert.Equal(80, f.Data.Length);           // 8 段相同 8 字节 + 16 字节尾
        Assert.Equal(0x1f, f.Data[0]);
        Assert.Equal(0x41, f.Data[7]);
        Assert.Equal(0xea, f.Data[^1]);
        Assert.Equal(0x01, f.ToBytes()[0]);
    }

    [Fact]
    public void DecodeCount_取19到23字节()
    {
        var bs = new byte[23];
        BinaryPrimitives.WriteUInt32LittleEndian(bs.AsSpan(19, 4), 12345);
        Assert.Equal(12345, ExMessage.DecodeCount(bs));
    }

    [Fact]
    public void DecodeMarkets_解析市场表()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((ushort)2); // 数量
            // 项 1：category=1(期货) 名称"中国金融期货" market=8 简称"中金"
            w.Write((byte)1);
            var name1 = new byte[32];
            Endian.Gbk.GetBytes("中国金融期货交易所").CopyTo(name1, 0);
            w.Write(name1);
            w.Write((byte)8);
            var short1 = new byte[2];
            Endian.Gbk.GetBytes("沪").CopyTo(short1, 0); // 简称仅 2 字节 = 1 个汉字
            w.Write(short1);
            w.Write(new byte[28]);
            // 项 2：全 0 → 跳过
            w.Write(new byte[64]);
        }
        var markets = ExMessage.DecodeMarkets(ms.ToArray());
        Assert.Single(markets);
        Assert.Equal(8, markets[0].Market);
        Assert.Equal(1, markets[0].Category);
        Assert.Equal("中国金融期货交易所", markets[0].Name);
        Assert.Equal("沪", markets[0].ShortName);
    }

    [Fact]
    public void DecodeQuote_五档行情()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((byte)8);                       // market
            w.Write(System.Text.Encoding.ASCII.GetBytes("IF2609")); // code 9 字节区（ASCII，勿用 char[]）
            w.Write(new byte[3]);
            w.Write((uint)0);                       // 4 字节跳过
            w.Write(4000.5f);                       // PreClose
            w.Write(4010f);                         // Open
            w.Write(4050f);                         // High
            w.Write(3990f);                         // Low
            w.Write(4020f);                         // Price
            w.Write(100u);                          // 开仓
            w.Write(0u); w.Write(5000u);            // 跳4 + 总量
            w.Write(200u);                          // 现量
            w.Write(0u); w.Write(3000u); w.Write(2000u); w.Write(0u); w.Write(70000u);
            for (int i = 0; i < 5; i++) { w.Write(4019f + i); }
            for (int i = 0; i < 5; i++) { w.Write((uint)(100 + i)); }
            for (int i = 0; i < 5; i++) { w.Write(4021f + i); }
            for (int i = 0; i < 5; i++) { w.Write((uint)(50 + i)); }
        }
        var q = ExMessage.DecodeQuote(ms.ToArray());
        Assert.Equal(8, q.Market);
        Assert.Equal("IF2609", q.Code);
        Assert.Equal(4000.5, q.PreClose, 6);
        Assert.Equal(4020, q.Price, 6);
        Assert.Equal(5000u, q.ZongLiang);
        Assert.Equal(70000u, q.ChiCang);
        Assert.Equal(4019, q.Bid[0], 6);
        Assert.Equal(54u, q.AskVol[4]); // AskVol = 50,51,52,53,54
    }

    [Fact]
    public void DecodeBars_日线两根()
    {
        // 头部 18 字节（cnt 在 [18:20]）+ 每根 32 字节
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write(new byte[18]);
            w.Write((ushort)2);
            // 根 1：日期 20240102
            w.Write(BitConverter.GetBytes(20240102u));
            w.Write(4000f); w.Write(4010f); w.Write(3990f); w.Write(4005f);
            w.Write(70000u); w.Write(5000u); w.Write(4002.5f);
            // 根 2：20240103
            w.Write(BitConverter.GetBytes(20240103u));
            w.Write(4005f); w.Write(4020f); w.Write(4000f); w.Write(4015f);
            w.Write(71000u); w.Write(5100u); w.Write(4007f);
        }
        var bars = ExMessage.DecodeBars(ms.ToArray(), KlineType.Day);
        Assert.Equal(2, bars.Count);
        Assert.Equal("2024-01-02", bars[0].Datetime);
        Assert.Equal(4000, bars[0].Open, 6);
        Assert.Equal(4005, bars[0].Close, 6);
        Assert.Equal(70000u, bars[0].Position);
        Assert.Equal(4002.5, bars[0].Price, 6);
        Assert.Equal("2024-01-03", bars[1].Datetime);
    }

    [Fact]
    public void FrameBars_请求结构()
    {
        var f = ExMessage.FrameBars(KlineType.Day, 8, "IF2609", 0, 800);
        Assert.Equal(ExConsts.TypeExBars, f.Type);
        Assert.Equal(0x01, f.ToBytes()[0]);     // 前缀 0x01
        Assert.Equal(8, f.Data[0]);             // market
        Assert.Equal(KlineType.Day, f.Data[10]);
        Assert.Equal(1, f.Data[12]);            // 复权标志
        Assert.Equal(800, BitConverter.ToUInt16(f.Data, 18));
    }

    [Fact]
    public void DecodeMinute_与DecodeTrade()
    {
        // 分时：头部 12 字节 + num(2) + 每条 18 字节
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write(new byte[10]);
            w.Write((ushort)2); // num 在 [10:12]
            w.Write((ushort)570); w.Write(4000f); w.Write(4005f); w.Write(100u); w.Write(10u);
            w.Write((ushort)571); w.Write(4001f); w.Write(4006f); w.Write(101u); w.Write(11u);
        }
        var ticks = ExMessage.DecodeMinute(ms.ToArray());
        Assert.Equal(2, ticks.Count);
        Assert.Equal(9, ticks[0].Hour);       // 570/60
        Assert.Equal(30, ticks[0].Minute);    // 570%60
        Assert.Equal(4000, ticks[0].Price, 6);
        Assert.Equal(4005, ticks[0].AvgPrice, 6);

        // 分笔：头部 16 字节 + num(2) + 每条 16 字节
        var ms2 = new MemoryStream();
        using (var w = new BinaryWriter(ms2))
        {
            w.Write(new byte[14]);
            w.Write((ushort)1); // num 在 [14:16]
            w.Write((ushort)571);       // 09:31
            w.Write(401950u);           // 原始整数价格（尺度未确认）
            w.Write(10u);
            w.Write(5);                 // 增仓正 → 买
            w.Write(unchecked((ushort)93105));     // 93105 → second = 3105 > 59 → 0
        }
        var trades = ExMessage.DecodeTrade(ms2.ToArray());
        Assert.Single(trades);
        Assert.Equal(9, trades[0].Hour);
        Assert.Equal(31, trades[0].Minute);
        Assert.Equal(0, trades[0].Second);  // 3105 > 59 → 0
        Assert.Equal(5, trades[0].ZengCang);
        Assert.Equal(1, trades[0].Direction);
    }
}

/// <summary>ExConn 集成测试（Mock 服务器）</summary>
public class ExConnTests
{
    private static async Task<bool> ReadFullAsync(NetworkStream s, byte[] buf, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(offset), ct);
            if (n <= 0)
            {
                return false;
            }
            offset += n;
        }
        return true;
    }

    private static byte[] BuildResponse(uint msgId, ushort type, byte[] body)
    {
        var frame = new byte[16 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, Frame.ResponsePrefix);
        frame[4] = 0x1C;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5, 4), msgId);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(10, 2), type);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(12, 2), (ushort)body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(14, 2), (ushort)body.Length);
        Array.Copy(body, 0, frame, 16, body.Length);
        return frame;
    }

    [Fact]
    public async Task ExConn_GetCount_与GetMarkets()
    {
        var cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var task = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            var stream = client.GetStream();
            var header = new byte[12];
            while (true)
            {
                if (!await ReadFullAsync(stream, header, cts.Token)) break;
                ushort length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
                if (length > 2)
                {
                    var skip = new byte[length - 2];
                    if (!await ReadFullAsync(stream, skip, cts.Token)) break;
                }
                uint msgId = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1, 4));
                ushort type = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10, 2));
                byte[] body;
                if (type == ExConsts.TypeExCount)
                {
                    body = new byte[23];
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(19, 4), 66888);
                }
                else
                {
                    body = Array.Empty<byte>();
                }
                await stream.WriteAsync(BuildResponse(msgId, type, body), cts.Token);
            }
            listener.Stop();
        }, cts.Token);

        try
        {
            using var conn = await ExConn.DialHostsAsync(new[] { $"127.0.0.1:{port}" },
                new ConnectionOptions { Redial = false, DialTimeoutMs = 5000 });
            Assert.True(conn.Connected);
            var count = await conn.GetInstrumentsCountAsync();
            Assert.Equal(66888, count);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { task.Wait(1000); } catch { }
        }
    }
}
