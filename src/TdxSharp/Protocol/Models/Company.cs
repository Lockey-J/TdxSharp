using System.Buffers.Binary;
using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>F10 公司信息协议常量（对应 Go model_company.go）</summary>
public static class CompanyConsts
{
    public const ushort TypeCompanyCat = 0x02CF;     // 公司信息分类（F10 目录）
    public const ushort TypeCompanyContent = 0x02D0; // 公司信息内容
}

/// <summary>F10 分类条目（指向资讯文件的某段，对应 Go CompanyCategory）</summary>
public class CompanyCategory
{
    /// <summary>分类名（公司概况/财务分析/分红扩股…）</summary>
    public string Name { get; set; } = "";

    /// <summary>资讯文件名</summary>
    public string Filename { get; set; } = "";

    /// <summary>文件内偏移</summary>
    public uint Start { get; set; }

    /// <summary>内容长度</summary>
    public uint Length { get; set; }
}

public static class CompanyMessage
{
    /// <summary>截取到首个 0x00（定长 null 填充字段）</summary>
    private static byte[] CutAtNull(byte[] b)
    {
        int i = Array.IndexOf(b, (byte)0);
        return i >= 0 ? b[..i] : b;
    }

    /// <summary>F10 分类请求帧。market: 0 深、1 沪、2 京</summary>
    public static Frame FrameCategory(byte market, string code)
    {
        var data = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0, 2), market);
        System.Text.Encoding.ASCII.GetBytes(code).CopyTo(data, 2);
        return new Frame(CompanyConsts.TypeCompanyCat, data, Message.Control01);
    }

    /// <summary>解析 F10 分类列表（每条 152 字节）</summary>
    public static List<CompanyCategory> DecodeCategory(byte[] bs)
    {
        if (bs.Length < 2)
        {
            throw new EndOfStreamException("数据不足");
        }
        int num = Endian.ToUInt16(bs.AsSpan(0, 2));
        if (bs.Length - 2 < num * 152)
        {
            throw new EndOfStreamException("数据不足");
        }
        var output = new List<CompanyCategory>(num);
        int pos = 2;
        for (int i = 0; i < num; i++)
        {
            var name = Endian.GbkToUtf8(CutAtNull(bs[pos..(pos + 64)]));
            var filename = System.Text.Encoding.ASCII.GetString(CutAtNull(bs[(pos + 64)..(pos + 144)]));
            output.Add(new CompanyCategory
            {
                Name = name,
                Filename = filename,
                Start = Endian.ToUInt32(bs.AsSpan(pos + 144, 4)),
                Length = Endian.ToUInt32(bs.AsSpan(pos + 148, 4)),
            });
            pos += 152;
        }
        return output;
    }

    /// <summary>F10 内容请求帧</summary>
    public static Frame FrameContent(byte market, string code, string filename,
        uint start, uint length)
    {
        var data = new byte[102];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0, 2), market);
        System.Text.Encoding.ASCII.GetBytes(code).CopyTo(data, 2);
        System.Text.Encoding.ASCII.GetBytes(filename).CopyTo(data, 10); // 80 字节区
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(90, 4), start);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(94, 4), length);
        return new Frame(CompanyConsts.TypeCompanyContent, data, Message.Control01);
    }

    /// <summary>解析 F10 内容（GBK 文本，前 12 字节头）</summary>
    public static string DecodeContent(byte[] bs)
    {
        if (bs.Length < 12)
        {
            throw new EndOfStreamException("数据不足");
        }
        int length = Endian.ToUInt16(bs.AsSpan(10, 2));
        int end = 12 + length;
        if (end > bs.Length)
        {
            throw new EndOfStreamException("数据不足");
        }
        return Endian.GbkToUtf8(bs[12..end]);
    }
}
