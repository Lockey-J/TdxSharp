namespace TdxSharp.Protocol.Models;

/// <summary>
/// K线（对应 Go: protocol/model_kline.go 的 Kline）。
/// 价格使用 float64 元值（指数为点），成交额为元；成交量保留标准协议口径。
/// </summary>
public class Kline
{
    /// <summary>昨收价，元（指数为点）</summary>
    public double Last { get; set; }

    /// <summary>开盘价</summary>
    public double Open { get; set; }

    /// <summary>最高价</summary>
    public double High { get; set; }

    /// <summary>最低价</summary>
    public double Low { get; set; }

    /// <summary>收盘价/该周期最新价</summary>
    public double Close { get; set; }

    /// <summary>成交单数，不一定有值</summary>
    public int Order { get; set; }

    /// <summary>原始量：股票通常为手、标准指数为股；指标/本地文件须先统一为手</summary>
    public long Volume { get; set; }

    /// <summary>成交额，元</summary>
    public double Amount { get; set; }

    /// <summary>时间</summary>
    public DateTime Time { get; set; }

    /// <summary>上涨数量，指数有效</summary>
    public int UpCount { get; set; }

    /// <summary>下跌数量，指数有效</summary>
    public int DownCount { get; set; }

    /// <summary>标准协议解码得到的原始数量槽位，供按证券与周期规则无损换算</summary>
    public long WireVolume { get; set; }

    /// <summary>最高价与最低价之差，单位与价格相同</summary>
    public double MaxDifference() => High - Low;

    /// <summary>价格涨跌额；无昨收时相对开盘价计算</summary>
    public double RisePrice() =>
        Last == 0 ? Close - Open : Close - Last;

    /// <summary>涨跌幅（小数比例，如 0.0123 表示 1.23%）；无昨收且无开盘价时不可计算</summary>
    public (double Rate, bool Available) RiseRate()
    {
        var basePrice = Last != 0 ? Last : Open;
        if (basePrice == 0)
        {
            return (0, false);
        }
        return (RisePrice() / basePrice, true);
    }

    public override string ToString()
    {
        var (rate, available) = RiseRate();
        return $"{Time:yyyy-MM-dd HH:mm:ss} 昨收盘：{Last:0.###} 开盘价：{Open:0.###} 最高价：{High:0.###} 最低价：{Low:0.###} 收盘价：{Close:0.###} 涨跌：{RisePrice():0.###} 涨跌幅：{(available ? rate * 100 : 0):0.##}% 成交量：{Volume} 成交额：{Amount:0.##} 涨跌数: {UpCount}/{DownCount}";
    }
}

/// <summary>K线响应（对应 Go: protocol/model_kline.go 的 KlineResp）</summary>
public class KlineResp
{
    public ushort Count { get; set; }

    public List<Kline> List { get; set; } = new();
}
