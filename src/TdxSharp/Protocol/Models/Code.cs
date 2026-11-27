namespace TdxSharp.Protocol.Models;

/// <summary>股票数量响应（对应 Go: protocol/model_count.go 的 CountResp）</summary>
public class CountResp
{
    public ushort Count { get; set; }
}

/// <summary>代码表条目（对应 Go: protocol/model_code.go 的 Code）</summary>
public class Code
{
    /// <summary>股票名称</summary>
    public string Name { get; set; } = "";

    /// <summary>股票代码</summary>
    public string Symbol { get; set; } = "";

    /// <summary>倍数，基本是 0x64=100</summary>
    public ushort Multiple { get; set; }

    /// <summary>小数点，基本是 2</summary>
    public sbyte Decimal { get; set; }

    /// <summary>代码表的昨收参考值，指数为点；个股无效，其他品种语义待确认</summary>
    public double LastPrice { get; set; }

    public override string ToString() => $"{Symbol}({Name})";
}

/// <summary>代码列表响应（对应 Go: protocol/model_code.go 的 CodeResp）</summary>
public class CodeResp
{
    public ushort Count { get; set; }

    public List<Code> List { get; set; } = new();
}
