using System.Text.RegularExpressions;

namespace TdxSharp.Protocol;

/// <summary>交易所（对应 Go: market.Exchange，标准市场缩写）</summary>
public enum Exchange
{
    /// <summary>未识别（-1，避免与 wire 市场号 0=SZ 冲突）</summary>
    None = -1,
    /// <summary>深圳证券交易所（wire 市场号 0）</summary>
    SZ = 0,
    SH = 1,   // 上海证券交易所（wire 市场号 1）
    BJ = 2,   // 北京证券交易所（wire 市场号 2）
    HK,       // 香港交易所（中国香港）
    US,       // 美国
    CFF,      // 中国金融期货交易所
    CZC,      // 郑州商品交易所
    DCE,      // 大连商品交易所
    SHF,      // 上海期货交易所
    GFE,      // 广州期货交易所
    QHZ,      // 上海国际能源交易中心（旗下）
}

/// <summary>市场协议类型（对应 Go: market.MarketProtocol）</summary>
public enum MarketProtocol : byte
{
    Standard = 0,   // 标准行情（7709）
    Extended = 1,   // 扩展行情（7727）
}

/// <summary>品种安全类别（对应 Go: market.SecurityKind）</summary>
public enum SecurityKind : byte
{
    Stock = 0,
    Index,
    Fund,
    Bond,
    Block,
    Future,
    Other,
}

/// <summary>
/// 市场识别与代码解析（对应 Go: protocol/market/code.go 的号段规则部分）。
/// 支持形式：sz000001 / 000001.SZ / 裸 6 位代码自动补前缀 / 港股 5 位数字 / 美股字母代码。
/// </summary>
public static class Market
{
    // 标准行情市场号（对应 Go: market.MarketSH 等）
    public const int MarketSH = 1;
    public const int MarketSZ = 0;
    public const int MarketBJ = 2;
    public const int MarketHK = 31;
    public const int MarketUS = 74;
    public const int MarketCFF = 8;
    public const int MarketCZC = 3;
    public const int MarketDCE = 4;
    public const int MarketSHF = 113;
    public const int MarketGFE = 261;

    /// <summary>交易所缩写（对应 Go Exchange.String()）</summary>
    public static string Abbr(this Exchange ex) => ex switch
    {
        Exchange.SH => "sh",
        Exchange.SZ => "sz",
        Exchange.BJ => "bj",
        Exchange.HK => "hk",
        Exchange.US => "us",
        Exchange.CFF => "cff",
        Exchange.CZC => "czc",
        Exchange.DCE => "dce",
        Exchange.SHF => "shf",
        Exchange.GFE => "gfe",
        Exchange.QHZ => "qhz",
        _ => "",
    };

    /// <summary>交易所中文名（对应 Go Exchange.Name()）</summary>
    public static string Name(this Exchange ex) => ex switch
    {
        Exchange.SH => "上海",
        Exchange.SZ => "深圳",
        Exchange.BJ => "北交",
        Exchange.HK => "香港",
        Exchange.US => "美国",
        Exchange.CFF => "中金",
        Exchange.CZC => "郑商",
        Exchange.DCE => "大商",
        Exchange.SHF => "上期",
        Exchange.GFE => "广期",
        Exchange.QHZ => "能交",
        _ => "",
    };

    /// <summary>按缩写/中文名解析交易所（对应 Go ParseExchange，大小写均可）</summary>
    public static bool TryParseExchange(string s, out Exchange ex)
    {
        ex = Exchange.None;
        if (string.IsNullOrEmpty(s))
        {
            return false;
        }
        var lower = s.ToLowerInvariant();
        foreach (Exchange e in Enum.GetValues<Exchange>())
        {
            if (e == Exchange.None)
            {
                continue;
            }
            if (lower == e.Abbr() || s == e.Name())
            {
                ex = e;
                return true;
            }
        }
        return false;
    }

    // ---------- 旧格式号段规则（对应 Go code.go 私有判断） ----------

    public static bool IsDigits(string s)
    {
        if (string.IsNullOrEmpty(s))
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

    /// <summary>是否美股代码（1~5 位字母，可含 . 与 -，如 BRK.B）</summary>
    public static bool IsStockSymbol(string s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 5)
        {
            return false;
        }
        foreach (char c in s)
        {
            if (char.IsAsciiLetter(c) || c == '.' || c == '-')
            {
                continue;
            }
            return false;
        }
        return true;
    }

    /// <summary>是否期货合约代码（字母+数字混合，如 IF2609）</summary>
    public static bool IsFuturesCode(string s)
    {
        if (s.Length < 2 || s.Length > 6)
        {
            return false;
        }
        bool hasLetter = false, hasDigit = false;
        foreach (char c in s)
        {
            if (char.IsAsciiLetter(c))
            {
                hasLetter = true;
            }
            else if (char.IsAsciiDigit(c))
            {
                hasDigit = true;
            }
            else
            {
                return false;
            }
        }
        return hasLetter && hasDigit;
    }

    public static bool IsSHStock(string code) =>
        code.Length == 6 && code[0] == '6';

    public static bool IsSZStock(string code) =>
        code.Length == 6 && (code[0] == '0' || code.StartsWith("30"));

    public static bool IsBJStock(string code) =>
        code.Length == 6 && code.StartsWith("92");

    public static bool IsSHETF(string code)
    {
        if (code.Length != 6)
        {
            return false;
        }
        return code.StartsWith("50") || code.StartsWith("51") || code.StartsWith("52") ||
               code.StartsWith("53") || code.StartsWith("56") || code.StartsWith("58"); // 55 不是
    }

    public static bool IsSZETF(string code) =>
        code.Length == 6 && (code.StartsWith("15") || code.StartsWith("16"));

    public static bool IsBJETF(string code) => false;

    public static bool IsSHIndex(string code) =>
        code.Length == 6 && (code.StartsWith("000") || code == "999999");

    public static bool IsSZIndex(string code) =>
        code.Length == 6 && code.StartsWith("399");

    public static bool IsBJIndex(string code) =>
        code.Length == 6 && code.StartsWith("899");

    /// <summary>板块指数：880xxx（概念/风格/地区）881xxx（行业），归属上海</summary>
    public static bool IsBlock(string code) =>
        code.Length == 6 && (code.StartsWith("880") || code.StartsWith("881"));

    /// <summary>沪市可转债：110/111/113/118</summary>
    public static bool IsSHBond(string code) =>
        code.Length == 6 &&
        (code.StartsWith("110") || code.StartsWith("111") ||
         code.StartsWith("113") || code.StartsWith("118"));

    /// <summary>深市可转债：123/125/126/127/128</summary>
    public static bool IsSZBond(string code) =>
        code.Length == 6 &&
        (code.StartsWith("123") || code.StartsWith("125") || code.StartsWith("126") ||
         code.StartsWith("127") || code.StartsWith("128"));

    // ---------- 公开分类入口 ----------

    /// <summary>是否股票（sz000001 等 8 位带前缀形式或点后缀形式）</summary>
    public static bool IsStock(string code) =>
        MatchesPrefixed(code, IsSHStock, IsSZStock, IsBJStock);

    /// <summary>是否可转债（8 位带前缀形式）</summary>
    public static bool IsConvertibleBond(string code)
    {
        if (code.Length != 8)
        {
            return false;
        }
        var lower = code.ToLowerInvariant();
        return (lower.StartsWith("sh") && IsSHBond(lower[2..])) ||
               (lower.StartsWith("sz") && IsSZBond(lower[2..]));
    }

    /// <summary>是否基金 ETF（sz159558 等）</summary>
    public static bool IsETF(string code) =>
        MatchesPrefixed(code, IsSHETF, IsSZETF, IsBJETF);

    /// <summary>是否指数（sh000001/sz399001/bj899100/板块 880xxx/881xxx）</summary>
    public static bool IsIndex(string code) =>
        MatchesPrefixed(code, c => IsSHIndex(c) || IsBlock(c), IsSZIndex, IsBJIndex);

    /// <summary>按"前缀+6位主体"或"主体.后缀"两种形式匹配分类函数</summary>
    private static bool MatchesPrefixed(string code,
        Func<string, bool> sh, Func<string, bool> sz, Func<string, bool> bj)
    {
        if (code.Length == 8)
        {
            var lower = code.ToLowerInvariant();
            var body = lower[2..];
            return lower.StartsWith("sh") && sh(body) ||
                   lower.StartsWith("sz") && sz(body) ||
                   lower.StartsWith("bj") && bj(body);
        }
        int dot = code.LastIndexOf('.');
        if (dot > 0 && TryParseExchange(code[(dot + 1)..], out var ex))
        {
            var body = code[..dot];
            return ex switch
            {
                Exchange.SH => sh(body),
                Exchange.SZ => sz(body),
                Exchange.BJ => bj(body),
                _ => false,
            };
        }
        return false;
    }

    // ---------- 代码解析 ----------

    /// <summary>解析结果：交易所 + 去掉前缀的代码主体</summary>
    public readonly record struct Instrument(Exchange Exchange, string Code)
    {
        public override string ToString() => Exchange.Abbr() + Code;
    }

    /// <summary>
    /// 解析证券代码（对应 Go DecodeCode 的标准市场路径）：
    /// 1. 带前缀 sz000001 / 上海600000；2. 点后缀 000001.SZ；
    /// 3. 裸 6 位数字自动补前缀；4. 5 位数字→港股；纯字母→美股；期货需显式前缀。
    /// </summary>
    public static Instrument ParseInstrument(string code)
    {
        code = code?.Trim() ?? "";
        if (code == "")
        {
            throw new ArgumentException("代码不能为空");
        }

        // 1. 带交易所前缀（最长前缀优先）
        if (TrySplitPrefix(code, out var inst))
        {
            return inst;
        }

        // 2. 带点后缀：主体.交易所缩写（美股 BRK.B 的后缀 B 不是交易所，继续走推断）
        int dot = code.LastIndexOf('.');
        if (dot > 0 && TryParseExchange(code[(dot + 1)..], out var ex2))
        {
            return new Instrument(ex2, NormalizeCode(ex2, code[..dot]));
        }

        // 3. 裸代码推断
        if (code.Length == 6 && IsDigits(code))
        {
            var prefixed = AddPrefix(code);
            if (prefixed == code)
            {
                throw new FormatException($"无法识别的代码: {code}");
            }
            return ParseInstrument(prefixed);
        }
        if (code.Length == 5 && IsDigits(code))
        {
            return new Instrument(Exchange.HK, code); // 港股 5 位数字，如 00700
        }
        if (IsStockSymbol(code))
        {
            if (TryParseExchange(code, out _))
            {
                throw new FormatException($"不能单独使用交易所前缀: {code}");
            }
            return new Instrument(Exchange.US, code.ToUpperInvariant());
        }
        if (IsFuturesCode(code))
        {
            throw new FormatException($"期货合约需显式交易所前缀,如 cff{code}");
        }
        throw new FormatException($"无法识别的代码: {code}");
    }

    /// <summary>
    /// 按"交易所前缀+代码主体"拆分。前缀取已知市场缩写/中文名（最长优先匹配），
    /// 且主体须通过该市场的代码格式校验（避免美股 SHOP 被拆成 sh+OP）。
    /// </summary>
    private static bool TrySplitPrefix(string s, out Instrument result)
    {
        result = default;
        var lower = s.ToLowerInvariant();
        var candidates = new List<(Exchange Ex, int Len)>();
        foreach (Exchange e in Enum.GetValues<Exchange>())
        {
            if (e == Exchange.None)
            {
                continue;
            }
            var abbr = e.Abbr();
            if (s.Length > abbr.Length && lower.StartsWith(abbr))
            {
                candidates.Add((e, abbr.Length));
            }
            var name = e.Name();
            if (name != "" && s.Length > name.Length && lower.StartsWith(name))
            {
                candidates.Add((e, name.Length));
            }
        }
        // 最长前缀优先
        candidates.Sort((a, b) => b.Len.CompareTo(a.Len));
        foreach (var (ex, len) in candidates)
        {
            var body = s[len..];
            if (IsStockSymbol(s))
            {
                continue; // 美股代码不以短前缀强拆，如 SHOP 不按 sh+OP
            }
            try
            {
                result = new Instrument(ex, NormalizeCode(ex, body));
                return true;
            }
            catch (FormatException)
            {
            }
        }
        return false;
    }

    /// <summary>按市场规则规范化代码主体（对应 Go normalizeCode 的简化标准路径）</summary>
    private static string NormalizeCode(Exchange ex, string body)
    {
        if (body == "")
        {
            throw new FormatException($"代码不能为空: {ex.Abbr()}");
        }
        switch (ex)
        {
            case Exchange.HK:
                if (!IsDigits(body) || body.Length is < 1 or > 5)
                {
                    throw new FormatException($"非法港股代码: {body}");
                }
                return body;
            case Exchange.US:
                if (!IsStockSymbol(body))
                {
                    throw new FormatException($"非法美股代码: {body}");
                }
                return body.ToUpperInvariant();
            case Exchange.CFF or Exchange.CZC or Exchange.DCE or Exchange.SHF or Exchange.GFE or Exchange.QHZ:
                if (IsStockSymbol(body))
                {
                    throw new FormatException($"非法代码: {body}");
                }
                if (body.Length > 6)
                {
                    throw new FormatException($"代码过长: {body}");
                }
                return body;
            default: // SH/SZ/BJ
                if (body.Length != 6 || !IsDigits(body))
                {
                    throw new FormatException($"代码长度错误,例如:SZ000001");
                }
                return body;
        }
    }

    /// <summary>
    /// 裸 6 位代码自动补前缀（对应 Go AddPrefix）：
    /// 000001 → sz000001（平安银行）而非 sh000001（上证指数）；
    /// 板块指数 880xxx/881xxx 补 sh；可转债按号段补 sh/sz。
    /// </summary>
    public static string AddPrefix(string code)
    {
        if (code.Length == 6)
        {
            if (IsSHStock(code)) return "sh" + code;
            if (IsSZStock(code)) return "sz" + code;
            if (IsBJStock(code)) return "bj" + code;
            if (IsSHETF(code)) return "sh" + code;
            if (IsSZETF(code)) return "sz" + code;
            if (IsBJETF(code)) return "bj" + code;
            if (IsSHIndex(code)) return "sh" + code;
            if (IsSZIndex(code)) return "sz" + code;
            if (IsBJIndex(code)) return "bj" + code;
            if (IsBlock(code)) return "sh" + code;
            if (IsSHBond(code)) return "sh" + code;
            if (IsSZBond(code)) return "sz" + code;
        }
        return code;
    }
}
