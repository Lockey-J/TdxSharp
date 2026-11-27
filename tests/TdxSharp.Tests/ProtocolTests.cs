using System.Buffers.Binary;
using TdxSharp.Protocol;
using Xunit;

namespace TdxSharp.Tests;

/// <summary>帧编解码测试，样例数据对照 Go 原版 protocol/frame_test.go</summary>
public class FrameTests
{
    [Fact]
    public void FrameToBytes_应与Go原版编码一致()
    {
        // 对照 Go: TestFrameBytes 期望 "0c0100000001030003000d0001"
        var frame = new Frame(Consts.TypeConnect, new byte[] { 0x01 })
        {
            MsgId = 1,
            Control = 1,
        };
        var hex = Convert.ToHexString(frame.ToBytes()).ToLowerInvariant();
        Assert.Equal("0c0100000001030003000d0001", hex);
    }

    [Fact]
    public void FrameToBytes_扩展行情前缀()
    {
        var frame = new Frame(Consts.TypeConnect, Array.Empty<byte>(), prefix: 0x01);
        var bytes = frame.ToBytes();
        Assert.Equal(0x01, bytes[0]);
        Assert.Equal(12, bytes.Length);
    }

    [Fact]
    public void Decode_真实响应样例_应解压成功()
    {
        // 对照 Go: TestDecode 的完整响应帧
        var s = "b1cb74001c00000000000d005100bd00789c6378c1cecb252ace6066c5b4898987b9050ed1f90cc5b74c18a5bc18c1b43490fecff09c81819191f13fc3c9f3bb169f5e7dfefeb5ef57f7199a305009308208e5b32bb6bcbf70148712002d7f1e13";
        var bs = Convert.FromHexString(s);

        var resp = Response.Decode(bs);

        // Go Uint32() 为小端读取：b1 cb 74 00 → 0x0074CBB1（0xB1CB7400 仅用于大端帧头匹配）
        Assert.Equal(0x0074CBB1u, resp.Prefix);
        Assert.Equal(0x1C, resp.Control);
        Assert.Equal(0x000Du, resp.Type); // 建立连接响应
        Assert.Equal(189, resp.Length);
        Assert.Equal(189, resp.Data.Length);
        // 解压后是 GBK 文本，应包含可读内容
        var text = Endian.GbkToUtf8(resp.Data);
        Assert.NotEmpty(text);
    }

    [Fact]
    public void Decode_长度不足_应抛异常()
    {
        Assert.Throws<InvalidDataException>(() => Response.Decode(new byte[10]));
    }

    [Fact]
    public void Decode_压缩长度不匹配_应抛异常()
    {
        var bs = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(bs, Frame.ResponsePrefix);
        Assert.Throws<InvalidDataException>(() => Response.Decode(bs));
    }

    [Fact]
    public void Decode_声明长度超限_应拒绝解压()
    {
        // 对照 Go: TestDecodeLimitsInflatedResponse——声明未压缩长度 1 但实际解压出 8MB，应失败
        using var ms = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(ms,
            System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(new byte[8 << 20]);
        }
        var compressed = ms.ToArray();
        var frame = new byte[16 + compressed.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(12, 2), (ushort)compressed.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(14, 2), 1);
        Array.Copy(compressed, 0, frame, 16, compressed.Length);

        Assert.Throws<InvalidDataException>(() => Response.Decode(frame));
    }

    [Fact]
    public void ReadFrom_从字节流读取完整帧()
    {
        // 构造带垃圾前缀 + 帧头 + 数据域的流
        var s = "b1cb74001c00000000000d005100bd00789c6378c1cecb252ace6066c5b4898987b9050ed1f90cc5b74c18a5bc18c1b43490fecff09c81819191f13fc3c9f3bb169f5e7dfefeb5ef57f7199a305009308208e5b32bb6bcbf70148712002d7f1e13";
        var frame = Convert.FromHexString(s);
        using var stream = new MemoryStream(new byte[] { 0xAA, 0xBB }.Concat(frame).ToArray());

        var result = Response.ReadFrom(stream);

        Assert.Equal(frame.Length, result.Length);
        Assert.Equal(frame, result);
    }
}

/// <summary>变长整数与线格式解码测试（对照 Go: protocol/decode.go）</summary>
public class WireDecoderTests
{
    [Fact]
    public void UInt16_UInt32_小端读取()
    {
        var d = new WireDecoder(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 });
        Assert.Equal(0x0201, d.UInt16());
        Assert.Equal(0x06050403u, d.UInt32());
        Assert.True(d.Ok);
    }

    [Fact]
    public void Number_单字节正数()
    {
        // 0x05: 数值位 5，无符号，无继续位
        var d = new WireDecoder(new byte[] { 0x05 });
        Assert.Equal(5, d.Number());
    }

    [Fact]
    public void Number_负数_符号位在首字节0x40()
    {
        // 0x40 | 0x05 = 0x45 → -5
        var d = new WireDecoder(new byte[] { 0x45 });
        Assert.Equal(-5, d.Number());
    }

    [Fact]
    public void Number_多字节续位()
    {
        // 首字节 0x83（数值3，继续），次字节 0x04 → 3 + (4<<6) = 259
        var d = new WireDecoder(new byte[] { 0x83, 0x04 });
        Assert.Equal(259, d.Number());
    }

    [Fact]
    public void Number_超出范围_应报错()
    {
        // 5 字节且第 5 字节值位超 0x0F
        var d = new WireDecoder(new byte[] { 0x81, 0x81, 0x81, 0x81, 0x7F });
        d.Number();
        Assert.False(d.Ok);
    }

    [Fact]
    public void Number_数据不足_应报错()
    {
        var d = new WireDecoder(new byte[] { 0x83, 0x84 });
        d.Number();
        Assert.False(d.Ok);
    }

    [Fact]
    public void Take_越界_保留第一个错误()
    {
        var d = new WireDecoder(new byte[] { 0x01 });
        Assert.Empty(d.Take(4));
        Assert.False(d.Ok);
        // 出错后不再消耗数据
        Assert.Empty(d.Take(1));
    }
}

/// <summary>字节序与 GBK 辅助测试（对照 Go: protocol/encoding.go）</summary>
public class EndianTests
{
    [Fact]
    public void ToUInt32_小端()
    {
        Assert.Equal(0x02089300u, Endian.ToUInt32(new byte[] { 0x00, 0x93, 0x08, 0x02 }));
    }

    [Fact]
    public void ToUInt16_单字节容忍()
    {
        Assert.Equal(0x0005, Endian.ToUInt16(new byte[] { 0x05 }));
        Assert.Equal(0x0000, Endian.ToUInt16(Array.Empty<byte>()));
    }

    [Fact]
    public void ToFloat32_往返()
    {
        var bytes = BitConverter.GetBytes(12.5f);
        Assert.Equal(12.5f, Endian.ToFloat32(bytes));
    }

    [Fact]
    public void GbkToUtf8_中文与NUL移除()
    {
        var gbk = Endian.Gbk.GetBytes("平安银行\0");
        var text = Endian.GbkToUtf8(gbk);
        Assert.Equal("平安银行", text);
    }
}
