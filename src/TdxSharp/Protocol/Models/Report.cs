using TdxSharp.Protocol;

namespace TdxSharp.Protocol.Models;

/// <summary>zhb.zip 内的常用配置文件名（对应 Go model_block.go 常量）</summary>
public static class ReportFiles
{
    public const string Zhb = "zhb.zip";           // 板块/配置数据总包
    public const string TdxZs = "tdxzs.cfg";       // 板块指数配置: 名称↔指数代码(880xxx/881xxx)
    public const string TdxZs3 = "tdxzs3.cfg";     // 板块指数配置扩展
    public const string TdxDsZs = "tdxdszs.cfg";   // 港股板块指数配置
    public const string TdxBk = "tdxbk.cfg";       // 概念板块简称↔全称
    public const string TdxBjMore = "tdxbjmore.cfg"; // 北交所代码↔名称
    public const string TdxHy = "tdxhy.cfg";       // 行业归属（通达信/申万）
    public const string TdxStat = "tdxstat.cfg";   // 个股综合统计指标
    public const string TdxStat2 = "tdxstat2.cfg"; // 个股资金流向 + 板块归属
    public const string Xgsg = "xgsg.cfg";         // 新股申购
    public const string SpBlock = "spblock.dat";   // 专业板块（中证2000 等大型指数成分）
    public const string Incon = "incon.dat";       // 行业分类代码表
}

/// <summary>板块指数定义（来自 tdxzs.cfg / tdxzs3.cfg / tdxdszs.cfg，对应 Go TdxZs）</summary>
public class TdxZs
{
    /// <summary>板块名称</summary>
    public string Name { get; set; } = "";

    /// <summary>板块指数代码(id)：880xxx 行业/概念，881xxx 地域，HKxxxx 港股</summary>
    public string Code { get; set; } = "";

    /// <summary>板块类型</summary>
    public ushort Type { get; set; }

    /// <summary>子类型</summary>
    public ushort SubType { get; set; }

    /// <summary>成分标识（成分文件序号或名称）</summary>
    public string Ref { get; set; } = "";
}

/// <summary>概念板块简称↔全称（tdxbk.cfg，4 字段 flag|简称|全称|flag2，对应 Go TdxBk）</summary>
public class TdxBk
{
    /// <summary>板块简称（block_*.dat 中使用）</summary>
    public string Short { get; set; } = "";

    /// <summary>板块全称（tdxzs.cfg 中使用）</summary>
    public string Full { get; set; } = "";
}

/// <summary>新股申购信息（xgsg.cfg，18 字段 GBK 文本 | 分隔，对应 Go TdxXgsg）</summary>
public class TdxXgsg
{
    /// <summary>[0] 市场 0=深 1=沪 2=京</summary>
    public byte Market { get; set; }

    /// <summary>[1] 申购代码</summary>
    public string Code { get; set; } = "";

    /// <summary>[2] 申购日期 YYYYMMDD</summary>
    public string Date { get; set; } = "";

    /// <summary>[3] 发行价，元/股</summary>
    public double IssuePrice { get; set; }

    /// <summary>[14] 证券名称</summary>
    public string Name { get; set; } = "";

    /// <summary>全部 18 个原始字段</summary>
    public string[] Fields { get; set; } = Array.Empty<string>();
}

/// <summary>个股综合统计指标（tdxstat.cfg 35 字段，对应 Go TdxStat，字段经实盘核验）</summary>
public class TdxStat
{
    /// <summary>[1] 市场 0=深 1=沪 2=京</summary>
    public byte Market { get; set; }

    /// <summary>[2] 证券代码</summary>
    public string Code { get; set; } = "";

    /// <summary>[5] 数据日期 YYYYMMDD</summary>
    public string Date { get; set; } = "";

    public double PeTtm { get; set; }      // [4] 市盈率(TTM)
    public int TrendDays { get; set; }     // [6] 连涨连跌天数（正涨负跌）
    public double ChangePct { get; set; }  // [7] 涨跌幅%
    public double PeStatic { get; set; }   // [10] 静态市盈率
    public double DivYield { get; set; }   // [11] 股息率%（通达信口径）

    public double Chg5 { get; set; }       // [28] 5日涨跌幅%
    public double Chg10 { get; set; }      // [30] 10日涨跌幅%
    public double Chg20 { get; set; }      // [18] 20日涨跌幅%
    public double Chg60 { get; set; }      // [20] 60日涨跌幅%
    public double ChgYtd { get; set; }     // [21] 年初至今涨跌幅%

    /// <summary>全部 35 个原始字段（0 基）</summary>
    public string[] Fields { get; set; } = Array.Empty<string>();
}

/// <summary>个股资金流向 + 板块归属（tdxstat2.cfg 21 字段，对应 Go TdxStat2）</summary>
public class TdxStat2
{
    /// <summary>[0] 市场</summary>
    public byte Market { get; set; }

    /// <summary>[1] 证券代码</summary>
    public string Code { get; set; } = "";

    /// <summary>[2] 数据日期 YYYYMMDD</summary>
    public string Date { get; set; } = "";

    /// <summary>[13] 板块指数代码(id)，可能为空</summary>
    public string BlockIndex { get; set; } = "";

    /// <summary>[3] 今日成交额（万元）</summary>
    public double Amount { get; set; }

    /// <summary>[5] 昨日成交额（万元）</summary>
    public double AmountPrev { get; set; }

    /// <summary>[16] IPO 发行价（元）</summary>
    public double IpoPrice { get; set; }

    /// <summary>[17] 52 周最高价（元）</summary>
    public double High52W { get; set; }

    /// <summary>[18] 52 周最低价（元）</summary>
    public double Low52W { get; set; }

    /// <summary>全部 21 个原始字段</summary>
    public string[] Fields { get; set; } = Array.Empty<string>();
}

/// <summary>行业归属（tdxhy.cfg，对应 Go TdxHy）</summary>
public class TdxHyItem
{
    /// <summary>0=深 1=沪</summary>
    public byte Market { get; set; }

    /// <summary>6 位代码</summary>
    public string Code { get; set; } = "";

    /// <summary>通达信新行业代码（T 前缀）</summary>
    public string TdxHy { get; set; } = "";

    /// <summary>申万行业代码（X 前缀）</summary>
    public string SwHy { get; set; } = "";
}

/// <summary>专业板块（spblock.dat，无成分上限，承载中证2000 等大型指数成分，对应 Go SpBlock）</summary>
public class SpBlock
{
    /// <summary>板块名称（已去除 '#' 前缀），如 "中证2000"</summary>
    public string Name { get; set; } = "";

    /// <summary>成分，7 字符 "市场(1)+代码(6)"：0=深 1=沪 2=北，如 "0000011"</summary>
    public List<string> Codes { get; set; } = new();
}

public static class ReportParser
{
    /// <summary>按行拆分 GBK 文本并去除 \r</summary>
    private static IEnumerable<string> Lines(byte[] data, bool gbk = true)
    {
        var text = gbk ? Endian.GbkToUtf8(data) : System.Text.Encoding.ASCII.GetString(data);
        return text.Split('\n').Select(l => l.TrimEnd('\r').TrimEnd('\0'));
    }

    private static string Field(string[] f, int i) => i < f.Length ? f[i] : "";

    /// <summary>解析十进制字符串为 ushort，失败返回 0（对应 Go Uint16FromStr）</summary>
    public static ushort Uint16FromStr(string s) =>
        ushort.TryParse(s.Trim(), out var n) ? n : (ushort)0;

    /// <summary>解析字符串为 double，失败/空返回 0（对应 Go Float64FromStr）</summary>
    public static double Float64FromStr(string s) =>
        double.TryParse(s.Trim(), out var f) ? f : 0;

    /// <summary>解析字符串为 int，失败/空返回 0（对应 Go IntFromStr）</summary>
    public static int IntFromStr(string s) =>
        int.TryParse(s.Trim(), out var n) ? n : 0;

    /// <summary>解析 tdxzs.cfg → 板块指数列表。每行 6 段：名称|指数代码|类型|子类型|flag|成分标识</summary>
    public static List<TdxZs> ParseTdxZs(byte[] data)
    {
        var output = new List<TdxZs>();
        foreach (var ln in Lines(data))
        {
            if (ln == "" || ln.StartsWith("#"))
            {
                continue;
            }
            var f = ln.Split('|');
            if (f.Length < 2 || f[0] == "" || f[1] == "")
            {
                continue;
            }
            output.Add(new TdxZs
            {
                Name = f[0],
                Code = f[1],
                Type = f.Length >= 3 ? Uint16FromStr(f[2]) : (ushort)0,
                SubType = f.Length >= 4 ? Uint16FromStr(f[3]) : (ushort)0,
                Ref = f.Length >= 6 ? f[5] : "",
            });
        }
        return output;
    }

    /// <summary>解析 tdxbk.cfg → 简称↔全称列表。每行 flag|简称|全称|flag2</summary>
    public static List<TdxBk> ParseTdxBk(byte[] data)
    {
        var output = new List<TdxBk>();
        foreach (var ln in Lines(data))
        {
            if (ln == "" || ln.StartsWith("#"))
            {
                continue;
            }
            var f = ln.Split('|');
            if (f.Length < 3 || f[1] == "" || f[2] == "")
            {
                continue;
            }
            output.Add(new TdxBk { Short = f[1], Full = f[2] });
        }
        return output;
    }

    /// <summary>解析 tdxbjmore.cfg → 北交所代码↔名称列表。每行 5 段：44|代码|市场|名称|flag|</summary>
    public static List<Code> ParseTdxBjMore(byte[] data)
    {
        var output = new List<Code>();
        foreach (var ln in Lines(data))
        {
            if (ln == "" || ln.StartsWith("#"))
            {
                continue;
            }
            var f = ln.Split('|');
            if (f.Length < 4 || f[1] == "")
            {
                continue;
            }
            output.Add(new Code { Symbol = f[1], Name = f[3] });
        }
        return output;
    }

    /// <summary>解析 xgsg.cfg → 新股申购列表</summary>
    public static List<TdxXgsg> ParseXgsg(byte[] data)
    {
        var output = new List<TdxXgsg>();
        foreach (var ln in Lines(data))
        {
            if (ln == "" || ln.StartsWith("#"))
            {
                continue;
            }
            var f = ln.Split('|');
            if (f.Length < 15 || f[1] == "")
            {
                continue;
            }
            output.Add(new TdxXgsg
            {
                Market = (byte)Uint16FromStr(f[0]),
                Code = f[1],
                Date = Field(f, 2),
                IssuePrice = Float64FromStr(Field(f, 3)),
                Name = Field(f, 14),
                Fields = f,
            });
        }
        return output;
    }

    /// <summary>解析 tdxstat.cfg → 个股综合统计列表</summary>
    public static List<TdxStat> ParseTdxStat(byte[] data)
    {
        var output = new List<TdxStat>();
        foreach (var ln in Lines(data))
        {
            if (ln == "" || ln.StartsWith("#"))
            {
                continue;
            }
            var f = ln.Split('|');
            if (f.Length < 5 || f[1] == "")
            {
                continue;
            }
            output.Add(new TdxStat
            {
                Market = (byte)Uint16FromStr(f[0]),
                Code = f[1],
                Date = Field(f, 4),
                PeTtm = Float64FromStr(Field(f, 3)),
                TrendDays = IntFromStr(Field(f, 5)),
                ChangePct = Float64FromStr(Field(f, 6)),
                PeStatic = Float64FromStr(Field(f, 9)),
                DivYield = Float64FromStr(Field(f, 10)),
                Chg5 = Float64FromStr(Field(f, 28)),
                Chg10 = Float64FromStr(Field(f, 30)),
                Chg20 = Float64FromStr(Field(f, 18)),
                Chg60 = Float64FromStr(Field(f, 20)),
                ChgYtd = Float64FromStr(Field(f, 21)),
                Fields = f,
            });
        }
        return output;
    }

    /// <summary>解析 tdxstat2.cfg → 资金流向列表</summary>
    public static List<TdxStat2> ParseTdxStat2(byte[] data)
    {
        var output = new List<TdxStat2>();
        foreach (var ln in Lines(data))
        {
            if (ln == "" || ln.StartsWith("#"))
            {
                continue;
            }
            var f = ln.Split('|');
            if (f.Length < 4 || f[1] == "")
            {
                continue;
            }
            output.Add(new TdxStat2
            {
                Market = (byte)Uint16FromStr(f[0]),
                Code = f[1],
                Date = Field(f, 2),
                BlockIndex = Field(f, 13),
                Amount = Float64FromStr(Field(f, 3)),
                AmountPrev = Float64FromStr(Field(f, 5)),
                IpoPrice = Float64FromStr(Field(f, 16)),
                High52W = Float64FromStr(Field(f, 17)),
                Low52W = Float64FromStr(Field(f, 18)),
                Fields = f,
            });
        }
        return output;
    }

    /// <summary>提取 证券代码→所属板块指数代码 映射，跳过无归属个股（对应 Go StockBlockIndex）</summary>
    public static Dictionary<string, string> StockBlockIndex(IEnumerable<TdxStat2> stats)
    {
        var m = new Dictionary<string, string>();
        foreach (var s in stats)
        {
            if (s.BlockIndex != "")
            {
                m[s.Code] = s.BlockIndex;
            }
        }
        return m;
    }

    /// <summary>解析 tdxhy.cfg → 行业归属列表。每行 市场|代码|通达信行业|||申万行业（ASCII 文本）</summary>
    public static List<TdxHyItem> ParseTdxHy(byte[] data)
    {
        var output = new List<TdxHyItem>();
        foreach (var ln in Lines(data, gbk: false))
        {
            if (ln == "")
            {
                continue;
            }
            var f = ln.Split('|');
            if (f.Length < 3 || f[0].Length == 0)
            {
                continue;
            }
            output.Add(new TdxHyItem
            {
                Market = (byte)(f[0][0] - '0'),
                Code = f[1],
                TdxHy = f[2],
                SwHy = f.Length >= 6 ? f[5] : f[^1],
            });
        }
        return output;
    }

    /// <summary>解析 spblock.dat → 专业板块列表（'#' 段头 + 7 位数字成分行）</summary>
    public static List<SpBlock> ParseSpBlock(byte[] data)
    {
        var output = new List<SpBlock>();
        SpBlock? current = null;
        foreach (var raw in Lines(data))
        {
            var ln = raw.Trim('\0');
            if (ln == "")
            {
                continue;
            }
            if (ln.StartsWith("#"))
            {
                current = new SpBlock { Name = ln[1..].Trim() };
                output.Add(current);
                continue;
            }
            if (current != null && IsSpCode(ln))
            {
                current.Codes.Add(ln);
            }
        }
        return output;
    }

    /// <summary>成分行：7 位纯数字</summary>
    private static bool IsSpCode(string s)
    {
        if (s.Length != 7)
        {
            return false;
        }
        foreach (char c in s)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>按名称取专业板块，未命中返回 null（对应 Go SpBlockByName）</summary>
    public static SpBlock? SpBlockByName(List<SpBlock> blocks, string name)
    {
        foreach (var b in blocks)
        {
            if (b.Name == name)
            {
                return b;
            }
        }
        return null;
    }

    /// <summary>
    /// 按板块名称用 tdxzs 配置回填板块指数代码(id)（对应 Go FillBlockIndex）。
    /// 直接未命中时用 tdxbk 简称→全称做二次匹配。返回命中数。
    /// </summary>
    public static int FillBlockIndex(List<Block> blocks, List<TdxZs> zs, List<TdxBk>? bk = null)
    {
        var nameToCode = new Dictionary<string, string>();
        foreach (var z in zs)
        {
            nameToCode[z.Name] = z.Code;
        }
        var shortToFull = new Dictionary<string, string>();
        if (bk != null)
        {
            foreach (var b in bk)
            {
                shortToFull[b.Short] = b.Full;
            }
        }
        int n = 0;
        foreach (var blk in blocks)
        {
            if (!nameToCode.TryGetValue(blk.Name, out var code))
            {
                if (shortToFull.TryGetValue(blk.Name, out var full) &&
                    nameToCode.TryGetValue(full, out code))
                {
                    // 命中
                }
                else
                {
                    continue;
                }
            }
            blk.Index = code;
            n++;
        }
        return n;
    }
}
