using System.Globalization;
using System.Text.Json;
using TdxSharp.Api.Modules.F10Finance.Storage;
using TdxSharp.Api.Modules.F10Finance.Tqlex;

namespace TdxSharp.Api.Modules.F10Finance.Parse;

/// <summary>一次采集的解析结果（实体行，按 report_date 聚合）</summary>
public sealed class F10ParsedData
{
    public List<CwZyzb> ZyZb { get; set; } = [];
    public List<CwZcfzb> ZcFzb { get; set; } = [];
    public List<CwLyb> Lyb { get; set; } = [];
    public List<CwXjllb> XjLlb { get; set; } = [];
    public List<CwGbjg> GbJg { get; set; } = [];
    /// <summary>zyzb 报告期最大日期（增量判断依据）</summary>
    public DateOnly? LatestBgDate { get; set; }
    public DateOnly? EarliestBgDate { get; set; }
}

/// <summary>
/// TQLEX ResultSet → 实体行解析。
/// 坑点：ColName 重复编码（zcfzb 两个 T120）按位置加 _2 后缀——与 f10_gen_fieldmap.py
/// 生成 F10FieldMap 的键严格一致；数值可能是 JSON number 也可能是字符串，都要接。
/// </summary>
public static class ResultSetParser
{
    /// <summary>解析一次全表采集（5 个响应）为实体行集合</summary>
    public static F10ParsedData ParseAll(string symbol,
        TqlexResponse zyzb, TqlexResponse zcfzb, TqlexResponse lyb, TqlexResponse xjllb, TqlexResponse gbjg)
    {
        var data = new F10ParsedData();
        ParseZyzb(symbol, zyzb, data);
        ParseTable0(symbol, zcfzb, data.ZcFzb, F10FieldMap.Zcfzb);
        ParseTable0(symbol, lyb, data.Lyb, F10FieldMap.Lyb);
        ParseTable0(symbol, xjllb, data.XjLlb, F10FieldMap.Xjllb);
        ParseGbjg(symbol, gbjg, data);
        PeriodDeriver.DeriveAll(data);
        return data;
    }

    // ---------------- zyzb：RS0 单季度 / RS1 报告期+审计意见 / RS2 扣非 ----------------
    private static void ParseZyzb(string symbol, TqlexResponse resp, F10ParsedData data)
    {
        var rs = resp.ResultSets;
        if (rs.Count < 3) throw new InvalidDataException("zyzb ResultSet 少于 3 个，接口结构变更");

        // RS[1] 报告期（rq + pinyin 列 + N* 镜像列跳过 + sjyj 文本）
        var byDate = new Dictionary<DateOnly, CwZyzb>();
        var (d1, canon1) = LocateColumns(rs[1]);
        for (int r = 0; r < rs[1].Content.Count; r++)
        {
            var row = rs[1].Content[r];
            var d = ToDate(row[d1]);
            if (d == null) continue;
            if (!byDate.TryGetValue(d.Value, out var e))
                byDate[d.Value] = e = new CwZyzb { Symbol = symbol, ReportDate = d.Value };
            for (int c = 0; c < canon1.Count; c++)
            {
                var key = canon1[c];
                if (key == null) continue;
                if (key == "sjyj")
                {
                    F10FieldMap.Sjyj(e, ToText(row[c]));
                    continue;
                }
                if (F10FieldMap.ZyZbBg.TryGetValue(key, out var set))
                    set(e, ToD(row[c]));
            }
        }

        // RS[2] 扣非净利润（rq + kfjlr）
        if (rs.Count > 2)
        {
            var (d2, canon2) = LocateColumns(rs[2]);
            for (int r = 0; r < rs[2].Content.Count; r++)
            {
                var row = rs[2].Content[r];
                var d = ToDate(row[d2]);
                if (d == null) continue;
                if (!byDate.TryGetValue(d.Value, out var e))
                    byDate[d.Value] = e = new CwZyzb { Symbol = symbol, ReportDate = d.Value };
                for (int c = 0; c < canon2.Count; c++)
                    if (canon2[c] is string key && F10FieldMap.ZyZbKf.TryGetValue(key, out var set))
                        set(e, ToD(row[c]));
            }
        }

        // RS[0] 按单季度（T002 + pinyin 列，直接落 _dj 列）
        if (rs.Count > 0)
        {
            var (d0, canon0) = LocateColumns(rs[0]);
            for (int r = 0; r < rs[0].Content.Count; r++)
            {
                var row = rs[0].Content[r];
                var d = ToDate(row[d0]);
                if (d == null) continue;
                if (!byDate.TryGetValue(d.Value, out var e))
                    byDate[d.Value] = e = new CwZyzb { Symbol = symbol, ReportDate = d.Value };
                for (int c = 0; c < canon0.Count; c++)
                    if (canon0[c] is string key && F10FieldMap.ZyZbDj.TryGetValue(key, out var set))
                        set(e, ToD(row[c]));
            }
        }

        data.ZyZb = byDate.Values.OrderBy(x => x.ReportDate).ToList();
        if (data.ZyZb.Count > 0)
        {
            data.EarliestBgDate = data.ZyZb[0].ReportDate;
            data.LatestBgDate = data.ZyZb[^1].ReportDate;
        }
    }

    // ---------------- 三大表：RS[0] 报告期全列（RS[末] 为元信息，丢弃） ----------------
    private static void ParseTable0<T>(string symbol, TqlexResponse resp, List<T> sink,
        Dictionary<string, Action<T, double?>> map) where T : class, new()
    {
        var rs = resp.ResultSets;
        if (rs.Count == 0) throw new InvalidDataException("ResultSet 为空，接口结构变更");
        var (dateIdx, canon) = LocateColumns(rs[0]);
        for (int r = 0; r < rs[0].Content.Count; r++)
        {
            var row = rs[0].Content[r];
            var d = ToDate(row[dateIdx]);
            if (d == null) continue;
            var e = new T();
            typeof(T).GetProperty("Symbol")!.SetValue(e, symbol);
            typeof(T).GetProperty("ReportDate")!.SetValue(e, d.Value);
            for (int c = 0; c < canon.Count; c++)
                if (canon[c] is string key && map.TryGetValue(key, out var set))
                    set(e, ToD(row[c]));
            sink.Add(e);
        }
        sink.Sort((a, b) =>
            ((DateOnly)typeof(T).GetProperty("ReportDate")!.GetValue(a)!).CompareTo(
             (DateOnly)typeof(T).GetProperty("ReportDate")!.GetValue(b)!));
    }

    // ---------------- gbjg：RS[0]（T002 + 5 个入库列） ----------------
    private static void ParseGbjg(string symbol, TqlexResponse resp, F10ParsedData data)
    {
        if (resp.ResultSets.Count == 0) return;
        var rs0 = resp.ResultSets[0];
        var (dateIdx, canon) = LocateColumns(rs0);
        for (int r = 0; r < rs0.Content.Count; r++)
        {
            var row = rs0.Content[r];
            var d = ToDate(row[dateIdx]);
            if (d == null) continue;
            var e = new CwGbjg { Symbol = symbol, ReportDate = d.Value };
            for (int c = 0; c < canon.Count; c++)
                if (canon[c] is string key && F10FieldMap.Gbjg.TryGetValue(key, out var set))
                    set(e, ToD(row[c]));
            data.GbJg.Add(e);
        }
        data.GbJg.Sort((a, b) => a.ReportDate.CompareTo(b.ReportDate));
    }

    // ---------------- 公共工具 ----------------

    /// <summary>定位日期列（首个内容为 yyyy-MM-dd 的列）+ 列名去重规范化（重复加 _2/_3）</summary>
    private static (int dateIdx, List<string?> canon) LocateColumns(TqlexResultSet rs)
    {
        var cols = rs.ColName;
        var canon = new List<string?>(cols.Count);
        var seen = new Dictionary<string, int>();
        foreach (var c in cols)
        {
            var n = seen.TryGetValue(c, out var k) ? k : 0;
            seen[c] = n + 1;
            canon.Add(n == 0 ? c : $"{c}_{n + 1}");
        }
        // 日期列: 用首个数据行探测（元信息行的日期列不适用）
        // 注意: 结果集可能整段为空（如北交所/新股的 zyzb RS0 单季度段），此时无法探测，
        // 返回 -1 由调用方按"空集跳过"处理；只有"有数据行却找不到日期列"才算结构变更
        int dateIdx = -1;
        if (rs.Content.Count > 0)
        {
            var row0 = rs.Content[0];
            for (int c = 0; c < canon.Count && c < row0.Count; c++)
            {
                if (ToDate(row0[c]) != null) { dateIdx = c; break; }
            }
            if (dateIdx < 0) throw new InvalidDataException("未找到日期列，接口结构变更");
        }
        return (dateIdx, canon);
    }

    public static DateOnly? ToDate(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return null;
        var s = e.GetString();
        if (string.IsNullOrEmpty(s) || s.Length < 10) return null;
        return DateOnly.TryParse(s.AsSpan(0, 10), CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>单元格数值: JSON number 直取；字符串 Invariant 解析；空/非数返回 null</summary>
    public static double? ToD(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Number)
            return e.TryGetDouble(out var d) ? d : null;
        if (e.ValueKind == JsonValueKind.String)
        {
            var s = e.GetString();
            if (string.IsNullOrWhiteSpace(s) || s == "-") return null;
            return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : null;
        }
        return null;
    }

    public static string? ToText(JsonElement e)
    {
        return e.ValueKind switch
        {
            JsonValueKind.String => e.GetString(),
            JsonValueKind.Number => e.GetRawText(),
            _ => null,
        };
    }
}
