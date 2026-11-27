using System.Buffers.Binary;
using System.Text;

namespace TdxSharp.Protocol;

/// <summary>
/// 字节序与编码辅助（对应 Go: protocol/encoding.go）。
/// 通达信协议整数均为小端；文本字段为 GBK。
/// </summary>
public static class Endian
{
    /// <summary>小端读取 uint32（对应 Go Uint32，容忍不足 4 字节的输入）</summary>
    public static uint ToUInt32(ReadOnlySpan<byte> bs)
    {
        if (bs.Length >= 4)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(bs);
        }
        uint n = 0;
        for (int i = 0; i < bs.Length; i++)
        {
            n |= (uint)bs[i] << (8 * i);
        }
        return n;
    }

    /// <summary>小端读取 uint16（对应 Go Uint16，容忍不足 2 字节的输入）</summary>
    public static ushort ToUInt16(ReadOnlySpan<byte> bs)
    {
        if (bs.Length >= 2)
        {
            return BinaryPrimitives.ReadUInt16LittleEndian(bs);
        }
        return bs.Length == 1 ? bs[0] : (ushort)0;
    }

    /// <summary>小端读取 float32（对应 Go Float32）</summary>
    public static float ToFloat32(ReadOnlySpan<byte> bs)
    {
        if (bs.Length < 4)
        {
            return 0f;
        }
        return BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(bs));
    }

    /// <summary>uint32 转小端字节</summary>
    public static byte[] GetBytes(uint value)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, value);
        return data;
    }

    /// <summary>uint16 转小端字节</summary>
    public static byte[] GetBytes(ushort value)
    {
        var data = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(data, value);
        return data;
    }

    private static Encoding? _gbk;

    /// <summary>GBK 编码器（首次使用时注册 CodePages 编码提供程序）</summary>
    public static Encoding Gbk
    {
        get
        {
            if (_gbk == null)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _gbk = Encoding.GetEncoding("GBK");
            }
            return _gbk;
        }
    }

    /// <summary>
    /// 将 GBK 文本解码为 UTF-8 字符串，并移除 NUL 字节（对应 Go GBKToUTF8）。
    /// </summary>
    public static string GbkToUtf8(byte[] text)
    {
        if (text == null || text.Length == 0)
        {
            return string.Empty;
        }
        var content = Gbk.GetString(text).Replace("\0", "");
        return content;
    }
}
