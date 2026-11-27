using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using TdxSharp;
using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>
/// 连接层集成测试：本地 TcpListener 模拟通达信服务器，验证握手、请求-响应关联、
/// 心跳、分页下载等。样例响应帧复用 Go 测试的真实连接响应。
/// </summary>
public class ConnectionTests
{
    /// <summary>模拟服务器：读取请求帧，回显应答（调用方提供的响应构造器）</summary>
    private record MockServer(int Port, Task Task, CancellationTokenSource Cts) : IDisposable
    {
        public void Dispose()
        {
            Cts.Cancel();
            try { Task.Wait(1000); } catch { }
        }
    }

    private static async Task<MockServer> StartMockAsync(
        Func<uint, byte[]> responder, Func<byte[], Task>? onRequest = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource();
        var task = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            var stream = client.GetStream();
            var header = new byte[12];
            while (!cts.IsCancellationRequested)
            {
                // 读 12 字节请求头
                if (!await ReadFullAsync(stream, header, cts.Token))
                {
                    break;
                }
                ushort length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
                var data = new byte[length - 2];
                if (length > 2 && !await ReadFullAsync(stream, data, cts.Token))
                {
                    break;
                }
                uint msgId = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1, 4));
                ushort type = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10, 2));
                if (onRequest != null)
                {
                    var frameBytes = header.Concat(data).ToArray();
                    await onRequest(frameBytes);
                }
                // 回响应帧：帧头 16 字节 + 数据
                var resp = BuildResponse(msgId, type, responder(msgId));
                await stream.WriteAsync(resp, cts.Token);
            }
            listener.Stop();
        }, cts.Token);
        return new MockServer(port, task, cts);
    }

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

    /// <summary>构造响应帧：帧头(16) + zlib(可选) 数据</summary>
    private static byte[] BuildResponse(uint msgId, ushort type, byte[] body, bool compress = true)
    {
        byte[] payload = body;
        ushort zipLength = (ushort)body.Length;
        if (compress && body.Length > 10)
        {
            var ms = new MemoryStream();
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, true))
            {
                zlib.Write(body);
            }
            payload = ms.ToArray();
            zipLength = (ushort)payload.Length;
        }
        var frame = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, Frame.ResponsePrefix);
        frame[4] = 0x1C; // 成功
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5, 4), msgId);
        frame[9] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(10, 2), type);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(12, 2), zipLength);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(14, 2), (ushort)body.Length);
        Array.Copy(payload, 0, frame, 16, payload.Length);
        return frame;
    }

    [Fact]
    public async Task Connect_握手与请求往返()
    {
        var server = await StartMockAsync(msgId =>
            BitConverter.GetBytes((ushort)0)); // 通用响应
        using (server)
        {
            using var conn = new TdxConnection(new ConnectionOptions
            {
                Setup = () => Message.Connect(),
                Heartbeat = () => Message.Heart(),
                Redial = false,
            });
            await conn.ConnectAsync(new[] { $"127.0.0.1:{server.Port}" });
            Assert.True(conn.Connected);

            var f = Message.Count(Exchange.SZ);
            var resp = (Response?)await conn.SendFrameAsync(f);
            Assert.NotNull(resp);
            Assert.Equal(f.MsgId, resp!.MsgId);
            Assert.Equal(0x1C, resp.Control);
            conn.Dispose();
        }
    }

    [Fact]
    public async Task StConn_GetCount_往返()
    {
        var server = await StartMockAsync(_ =>
        {
            var body = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(body, 5330); // 深市数量
            return body;
        });
        using (server)
        {
            using var conn = await StConn.DialAsync($"127.0.0.1:{server.Port}",
                new ConnectionOptions { Redial = false });
            var count = await conn.GetCountAsync(Exchange.SZ);
            Assert.Equal(5330, count);
        }
    }

    [Fact]
    public async Task StConn_GetKline_往返与厘差累加()
    {
        // 模拟 2 根日 K
        var server = await StartMockAsync(_ =>
        {
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms))
            {
                w.Write((ushort)2);
                w.Write(BitConverter.GetBytes(20240102u));
                w.Write((byte)0x00); w.Write((byte)0x3E); w.Write((byte)0x20); w.Write((byte)0x12);
                w.Write(BitConverter.GetBytes(12345f));
                w.Write(BitConverter.GetBytes(6789.5f));
                w.Write(BitConverter.GetBytes(20240103u));
                w.Write((byte)0x00); w.Write((byte)0x00); w.Write((byte)0x01); w.Write((byte)0x41);
                w.Write(BitConverter.GetBytes(100f));
                w.Write(BitConverter.GetBytes(999f));
            }
            return ms.ToArray();
        });
        using (server)
        {
            using var conn = await StConn.DialAsync($"127.0.0.1:{server.Port}",
                new ConnectionOptions { Redial = false });
            var resp = await conn.GetKlineAsync(KlineType.Day, "sz000001");

            Assert.Equal(2, resp.Count);
            Assert.Equal(0.062, resp.List[0].Close, 6);
            Assert.Equal(new DateTime(2024, 1, 2, 15, 0, 0), resp.List[0].Time);
            Assert.Equal(12345, resp.List[0].Volume);
            Assert.Equal(0.062, resp.List[1].Last, 6);
        }
    }

    [Fact]
    public async Task StConn_GetQuote_往返()
    {
        // 模拟 1 条报价：构造全部 50+ 变长字段（简化：数量字段）
        var server = await StartMockAsync(_ =>
        {
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms))
            {
                w.Write((ushort)0x0136);           // 响应前缀
                w.Write((ushort)1);                // 数量
                w.Write((byte)0x00);               // SZ
                w.Write("000001".ToCharArray());
                w.Write((ushort)0x0B32);           // 活跃度
                // close=0x32(50)，然后 4 个 number：+8,+2,+4,+1（单字节 ≤63 正数）
                w.Write((byte)0x32); w.Write((byte)0x08); w.Write((byte)0x02); w.Write((byte)0x04); w.Write((byte)0x01);
                // Reserved0..Reserved3、Volume、Intuition、Amount(u32)、Inside/Outer、Reserved2/3
                for (int i = 0; i < 4; i++) { w.Write((byte)0x01); }
                w.Write(BitConverter.GetBytes(500f));
                w.Write((byte)0x01); w.Write((byte)0x01);
                for (int i = 0; i < 2; i++) { w.Write((byte)0x01); }
                // 五档：每档 买价+卖价+买量+卖量
                for (int lv = 0; lv < 5; lv++)
                {
                    w.Write((byte)0x01); w.Write((byte)0x01); w.Write((byte)0x02); w.Write((byte)0x02);
                }
                w.Write((ushort)0); w.Write((byte)0x01); w.Write((byte)0x01); w.Write((byte)0x01); w.Write((byte)0x01);
                w.Write((ushort)0); w.Write((ushort)0x0B33);
            }
            return ms.ToArray();
        });
        using (server)
        {
            using var conn = await StConn.DialAsync($"127.0.0.1:{server.Port}",
                new ConnectionOptions { Redial = false });
            var quotes = await conn.GetQuoteAsync("sz000001");

            Assert.Single(quotes);
            var q = quotes[0];
            Assert.Equal("000001", q.Code);
            Assert.Equal(Exchange.SZ, q.Exchange);
            Assert.Equal(0.50, q.Kline.Close, 6); // 50 分 → 0.5 元
            Assert.Equal(0.51, q.BuyLevel[0].Price, 6); // close+1 分
            Assert.Equal(0.51, q.SellLevel[0].Price, 6);
        }
    }

    [Fact]
    public async Task SendFrame_请求超时()
    {
        // 服务器不回响应
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var acceptTask = listener.AcceptTcpClientAsync();
            using var conn = await StConn.DialAsync($"127.0.0.1:{port}",
                new ConnectionOptions { Redial = false, TimeoutMs = 300 });
            await acceptTask.WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAsync<TimeoutException>(() => conn.GetCountAsync(Exchange.SZ));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task GetReportFile_分块下载与Zip解压()
    {
        // 构造一个包含 tdxzs.cfg 的 zip
        var zipBuf = new MemoryStream();
        using (var zip = new ZipArchive(zipBuf, ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry("tdxzs.cfg");
            using var w = new StreamWriter(entry.Open());
            w.Write("轮动趋势|880081|5|2|0|轮动趋势\n");
        }
        var fileBytes = zipBuf.ToArray();
        uint chunk = BlockConsts.BlockChunk;
        var server = await StartMockAsync(_ => new byte[0]); // 占位，实际按请求分块

        // 使用 onRequest 上下文按块返回
        var cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            var stream = client.GetStream();
            var header = new byte[12];
            while (true)
            {
                if (!await ReadFullAsync(stream, header, cts.Token)) break;
                ushort length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
                var data = new byte[length - 2];
                if (length > 2 && !await ReadFullAsync(stream, data, cts.Token)) break;
                uint msgId = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1, 4));
                ushort type = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10, 2));
                if (type != BlockConsts.TypeBlockInfo)
                {
                    // 握手/心跳帧：回空响应
                    var empty = BuildResponse(msgId, type, Array.Empty<byte>());
                    await stream.WriteAsync(empty, cts.Token);
                    continue;
                }
                var filename = System.Text.Encoding.ASCII.GetString(
                    data.AsSpan(8, Math.Min(20, data.Length - 8))).TrimEnd('\0');
                int start = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
                var chunkData = fileBytes.Skip(start).Take((int)chunk).ToArray();
                // info 响应：前 4 字节块长度 + 数据
                var body = new byte[4 + chunkData.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)chunkData.Length);
                chunkData.CopyTo(body, 4);
                var resp = BuildResponse(msgId, BlockConsts.TypeBlockInfo, body);
                await stream.WriteAsync(resp, cts.Token);
            }
            listener.Stop();
        }, cts.Token);

        try
        {
            using var conn = await StConn.DialAsync($"127.0.0.1:{port}",
                new ConnectionOptions { Redial = false });
            var files = await conn.GetZhbFilesAsync();
            Assert.True(files.ContainsKey("tdxzs.cfg"));
            var zs = ReportParser.ParseTdxZs(files["tdxzs.cfg"]);
            Assert.Single(zs);
            Assert.Equal("880081", zs[0].Code);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { serverTask.Wait(1000); } catch { }
        }
    }

    [Fact]
    public async Task GetKlineDayAll_分页拉全()
    {
        // 每页返回 800 根，第 2 页返回 300 根（末页）
        var server = await StartMockAsync(msgId =>
        {
            int count = msgId == 2 ? 300 : 800; // MsgID 1 是握手，2/3 是数据
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms))
            {
                w.Write((ushort)count);
                for (int i = 0; i < count; i++)
                {
                    w.Write(BitConverter.GetBytes(20240101u));
                    w.Write((byte)0x01); w.Write((byte)0x01); w.Write((byte)0x01); w.Write((byte)0x01);
                    w.Write(BitConverter.GetBytes(1f));
                    w.Write(BitConverter.GetBytes(1f));
                }
            }
            return ms.ToArray();
        });
        using (server)
        {
            using var conn = await StConn.DialAsync($"127.0.0.1:{server.Port}",
                new ConnectionOptions { Redial = false });
            var resp = await conn.GetKlineDayAllAsync("sz000001", total: 2000);
            Assert.Equal(1100, resp.Count); // 800 + 300
        }
    }
}
