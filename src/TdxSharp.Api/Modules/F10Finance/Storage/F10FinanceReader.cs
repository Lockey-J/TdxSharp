using System.Data;
using TdxSharp.Api.Modules.F10Finance.Tqlex;

namespace TdxSharp.Api.Modules.F10Finance.Storage;

/// <summary>
/// F10 财务库读取器：供 /api/financial 补齐通达信协议缺失的字段。
/// 只读（raw ADO），与 F10DbContext（采集写入）分离。
/// </summary>
public interface IF10FinanceReader
{
    /// <summary>
    /// 取某股某表（zyzb/zcfzb/lyb/xjllb/gbjg）最新报告期整行 + 上年同期 + 上一报告期。
    /// symbol 为裸 6 位代码；未采集/库不可用返回 null。列名 = 库内 snake_case。
    /// </summary>
    Task<F10FinRows?> GetLatestAsync(string symbol, string table, CancellationToken ct);

    /// <summary>
    /// 取某股某表**全部历史报告期**（升序）。库无数据/不可用返回 null。
    /// 供 financial 端点输出全期序列(TSP 历史各期累积)。
    /// </summary>
    Task<List<F10PeriodRow>?> GetAllPeriodsAsync(string symbol, string table, CancellationToken ct);
}

/// <summary>单个报告期整行（列名 → 值，snake_case）。</summary>
public sealed class F10PeriodRow
{
    public DateOnly ReportDate { get; set; }
    public Dictionary<string, double?> Row { get; set; } = new();
}

public sealed class F10FinRows
{
    public DateOnly ReportDate { get; set; }
    /// <summary>最新报告期整行（列名 → 值；文本列跳过）</summary>
    public Dictionary<string, double?> Latest { get; set; } = new();
    /// <summary>上年同期（同比分母用；无则 null）</summary>
    public Dictionary<string, double?>? PrevYear { get; set; }
    /// <summary>上一报告期（平均存货等环比推导用；无则 null）</summary>
    public Dictionary<string, double?>? PrevPeriod { get; set; }
}

public sealed class F10FinanceReader : IF10FinanceReader
{
    private readonly string _connStr;
    private readonly ILogger<F10FinanceReader> _log;

    public F10FinanceReader(Microsoft.Extensions.Options.IOptions<F10Options> opt, ILogger<F10FinanceReader> log)
    {
        _connStr = opt.Value.ConnStr;
        _log = log;
    }

    private static readonly Dictionary<string, string> TableMap = new()
    {
        ["zyzb"] = "cw_zyzb",
        ["zcfzb"] = "cw_zcfzb",
        ["lyb"] = "cw_lyb",
        ["xjllb"] = "cw_xjllb",
        ["gbjg"] = "cw_gbjg",
    };

    public async Task<F10FinRows?> GetLatestAsync(string symbol, string table, CancellationToken ct)
    {
        if (!TableMap.TryGetValue(table, out var cw))
        {
            return null;
        }
        try
        {
            await using var conn = new MySqlConnector.MySqlConnection(_connStr);
            await conn.OpenAsync(ct);
            F10FinRows? result = null;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT * FROM {cw} WHERE symbol=@s ORDER BY report_date DESC LIMIT 2";
                cmd.Parameters.AddWithValue("@s", symbol);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    var (date, dict) = ReadRow(rd);
                    if (result == null)
                    {
                        result = new F10FinRows { ReportDate = date, Latest = dict };
                    }
                    else
                    {
                        result.PrevPeriod = dict;
                    }
                }
            }
            if (result == null)
            {
                return null;
            }
            // 上年同期（同比分母）
            var prevYearDate = result.ReportDate.AddYears(-1);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT * FROM {cw} WHERE symbol=@s AND report_date=@d LIMIT 1";
                cmd.Parameters.AddWithValue("@s", symbol);
                cmd.Parameters.AddWithValue("@d", prevYearDate);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct))
                {
                    result.PrevYear = ReadRow(rd).Dict;
                }
            }
            return result;
        }
        catch (Exception e)
        {
            _log.LogWarning("F10 读取 {Table}/{Symbol} 失败(忽略): {Msg}", table, symbol, e.Message);
            return null;
        }
    }

    public async Task<List<F10PeriodRow>?> GetAllPeriodsAsync(string symbol, string table, CancellationToken ct)
    {
        if (!TableMap.TryGetValue(table, out var cw))
        {
            return null;
        }
        try
        {
            await using var conn = new MySqlConnector.MySqlConnection(_connStr);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {cw} WHERE symbol=@s ORDER BY report_date ASC";
            cmd.Parameters.AddWithValue("@s", symbol);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<F10PeriodRow>();
            while (await rd.ReadAsync(ct))
            {
                var (date, dict) = ReadRow(rd);
                rows.Add(new F10PeriodRow { ReportDate = date, Row = dict });
            }
            return rows.Count > 0 ? rows : null;
        }
        catch (Exception e)
        {
            _log.LogWarning("F10 全期读取 {Table}/{Symbol} 失败(忽略): {Msg}", table, symbol, e.Message);
            return null;
        }
    }

    private static (DateOnly Date, Dictionary<string, double?> Dict) ReadRow(System.Data.Common.DbDataReader rd)
    {
        var dict = new Dictionary<string, double?>();
        DateOnly date = default;
        for (int i = 0; i < rd.FieldCount; i++)
        {
            var name = rd.GetName(i);
            if (name == "symbol")
            {
                continue;
            }
            if (rd.IsDBNull(i))
            {
                if (name != "report_date") dict[name] = null;
                continue;
            }
            if (name == "report_date")
            {
                date = DateOnly.FromDateTime(rd.GetDateTime(i));
                continue;
            }
            if (rd.GetFieldType(i) == typeof(double) || rd.GetFieldType(i) == typeof(decimal))
            {
                dict[name] = Convert.ToDouble(rd.GetValue(i));
            }
            else if (rd.GetFieldType(i) == typeof(long) || rd.GetFieldType(i) == typeof(int))
            {
                dict[name] = Convert.ToDouble(rd.GetValue(i));
            }
            // 文本列(sjyj 等)跳过
        }
        return (date, dict);
    }

}

/// <summary>F10 模块禁用时的空实现（端点照常工作, 仅无库补齐）</summary>
public sealed class NullF10FinanceReader : IF10FinanceReader
{
    public Task<F10FinRows?> GetLatestAsync(string symbol, string table, CancellationToken ct)
        => Task.FromResult<F10FinRows?>(null);

    public Task<List<F10PeriodRow>?> GetAllPeriodsAsync(string symbol, string table, CancellationToken ct)
        => Task.FromResult<List<F10PeriodRow>?>(null);
}
