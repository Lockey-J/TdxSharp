using System.Text.Json;

namespace TdxSharp.Api.Modules.F10Finance.Tqlex;

/// <summary>TQLEX 原始响应（PascalCase 键与官方一致）</summary>
public sealed class TqlexResponse
{
    public int ErrorCode { get; set; }
    public string? ErrorInfo { get; set; }
    public List<TqlexResultSet> ResultSets { get; set; } = [];
}

/// <summary>单个 ResultSet：ColName 列名 + Content 行（单元格可能为数字/字符串/null）</summary>
public sealed class TqlexResultSet
{
    public int Count { get; set; }
    public string? ResultSetKey { get; set; }
    public List<string> ColName { get; set; } = [];
    public List<List<JsonElement>> Content { get; set; } = [];
}
