using System.IO.Compression;
using System.Buffers.Binary;

namespace TdxSharp.Protocol;

/// <summary>数据帧（对应 Go: protocol/frame.go 的 Frame）</summary>
public class Frame
{
    /// <summary>标准行情帧头前缀</summary>
    public const byte StandardPrefix = 0x0C;

    /// <summary>响应帧头（大端读取，对应 Go PrefixResp = 0xB1CB7400）</summary>
    public const uint ResponsePrefix = 0xB1CB7400;

    /// <summary>消息 ID</summary>
    public uint MsgId { get; set; }

    /// <summary>控制码</summary>
    public byte Control { get; set; }

    /// <summary>请求类型（如建立连接、请求分时数据等）</summary>
    public ushort Type { get; set; }

    /// <summary>数据域</summary>
    public byte[] Data { get; set; } = Array.Empty<byte>();

    /// <summary>帧头前缀：0（默认）=标准行情 0x0C，扩展行情需置 0x01</summary>
    public byte Prefix { get; set; }

    public Frame() { }

    public Frame(ushort type, byte[]? data = null, byte control = 0x01, byte prefix = 0)
    {
        Type = type;
        Data = data ?? Array.Empty<byte>();
        Control = control;
        Prefix = prefix;
    }

    /// <summary>
    /// 编码为请求帧字节：
    /// 前缀(1) + 消息ID(4,LE) + 控制码(1) + 长度(2,LE) + 长度(2,LE) + 类型(2,LE) + 数据域。
    /// 长度 = 数据域长度 + 2。
    /// </summary>
    public byte[] ToBytes()
    {
        ushort length = (ushort)(Data.Length + 2);
        var data = new byte[12 + Data.Length];
        data[0] = Prefix != 0 ? Prefix : StandardPrefix;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1, 4), MsgId);
        data[5] = Control;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8, 2), length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10, 2), Type);
        Array.Copy(Data, 0, data, 12, Data.Length);
        return data;
    }
}

/// <summary>响应帧（对应 Go: protocol/frame.go 的 Response）</summary>
public class Response
{
    /// <summary>帧头前缀（0xB1CB7400）</summary>
    public uint Prefix { get; set; }

    /// <summary>响应控制码：0c 疑似错误，1c 为成功</summary>
    public byte Control { get; set; }

    /// <summary>消息 ID</summary>
    public uint MsgId { get; set; }

    /// <summary>未知，疑似响应控制码</summary>
    public byte Unknown { get; set; }

    /// <summary>响应类型，对应请求类型</summary>
    public ushort Type { get; set; }

    /// <summary>压缩数据长度</summary>
    public ushort ZipLength { get; set; }

    /// <summary>未压缩长度</summary>
    public ushort Length { get; set; }

    /// <summary>数据域（已解压）</summary>
    public byte[] Data { get; set; } = Array.Empty<byte>();

    /// <summary>
    /// 解码响应帧（帧头 16 字节 + 数据域）；ZipLength != Length 时做 zlib 解压。
    /// </summary>
    public static Response Decode(byte[] bs)
    {
        if (bs == null || bs.Length < 16)
        {
            throw new InvalidDataException("数据长度不足");
        }

        var resp = new Response
        {
            Prefix = Endian.ToUInt32(bs.AsSpan(0, 4)),
            Control = bs[4],
            MsgId = Endian.ToUInt32(bs.AsSpan(5, 4)),
            Unknown = bs[9],
            Type = Endian.ToUInt16(bs.AsSpan(10, 2)),
            ZipLength = Endian.ToUInt16(bs.AsSpan(12, 2)),
            Length = Endian.ToUInt16(bs.AsSpan(14, 2)),
            Data = bs[16..],
        };

        if (resp.ZipLength != bs.Length - 16)
        {
            throw new InvalidDataException(
                $"压缩数据长度不匹配,预期{resp.ZipLength + 16},得到{bs.Length}");
        }

        if (resp.ZipLength != resp.Length)
        {
            // 多解压一字节以识别超长响应，避免先完整解压再校验长度
            using var zlib = new ZLibStream(new MemoryStream(resp.Data, writable: false),
                CompressionMode.Decompress);
            var buffer = new byte[resp.Length + 1];
            int total = 0, n;
            while (total < buffer.Length &&
                   (n = zlib.Read(buffer, total, buffer.Length - total)) > 0)
            {
                total += n;
            }
            resp.Data = buffer[..total];
        }

        if (resp.Length != resp.Data.Length)
        {
            throw new InvalidDataException(
                $"解压数据长度不匹配,预期{resp.Length},得到{resp.Data.Length}");
        }

        return resp;
    }

    /// <summary>
    /// 从流中读取一帧完整响应字节（对应 Go ReadFrom）。
    /// 先逐字节滑动找到响应帧头 0xB1CB7400，再按压缩长度读取数据域。
    /// </summary>
    public static async Task<byte[]> ReadFromAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[16];
        int filled = 0;
        // 逐字节滑动直到匹配大端 PrefixResp
        while (true)
        {
            if (filled == 4)
            {
                if (BinaryPrimitives.ReadUInt32BigEndian(header) == Frame.ResponsePrefix)
                {
                    break;
                }
                Buffer.BlockCopy(header, 1, header, 0, 3);
                filled = 3;
            }
            int n = await stream.ReadAsync(header.AsMemory(filled, 1), ct);
            if (n <= 0)
            {
                throw new EndOfStreamException("流已结束,未找到响应帧头");
            }
            filled++;
        }
        await ReadExactlyAsync(stream, header.AsMemory(4, 12), ct);
        ushort length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12, 2));
        var result = new byte[16 + length];
        Buffer.BlockCopy(header, 0, result, 0, 16);
        await ReadExactlyAsync(stream, result.AsMemory(16, length), ct);
        return result;
    }
    /// <summary>同步版本：从流中读取一帧完整响应字节</summary>
    public static byte[] ReadFrom(Stream stream)
    {
        var header = new byte[16];
        int filled = 0;
        while (true)
        {
            if (filled == 4)
            {
                if (BinaryPrimitives.ReadUInt32BigEndian(header) == Frame.ResponsePrefix)
                {
                    break;
                }
                Buffer.BlockCopy(header, 1, header, 0, 3);
                filled = 3;
            }
            int n = stream.Read(header, filled, 1);
            if (n <= 0)
            {
                throw new EndOfStreamException("流已结束,未找到响应帧头");
            }
            filled++;
        }
        ReadExactly(stream, header, 4, 12);
        ushort length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12, 2));
        var result = new byte[16 + length];
        Buffer.BlockCopy(header, 0, result, 0, 16);
        ReadExactly(stream, result, 16, length);
        return result;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer,
        CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[offset..], ct);
            if (n <= 0)
            {
                throw new EndOfStreamException("流已结束,数据不足");
            }
            offset += n;
        }
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            int n = stream.Read(buffer, offset, count);
            if (n <= 0)
            {
                throw new EndOfStreamException("流已结束,数据不足");
            }
            offset += n;
            count -= n;
        }
    }
}
