using TdxSharp.Api.Modules.F10Finance.Storage;

namespace TdxSharp.Api.Modules.F10Finance.Parse;

/// <summary>
/// 归属期推导（规则已用官方 601666 四口径导出表全量验证 0 失败，见 docs/F10_FINANCE.md §3.1）：
/// - lyb/xjllb 单季度 _dj = 累计差分（本期累计 − 上季累计，Q1 单季 = Q1 累计；上季缺失/不连续/任一空值则 _dj 置空）；
/// - zcfzb 无单季度（时点数）；zyzb RS[0] 直接取，无需推导；年度/同季度与报告期子集同值，不落库。
/// </summary>
public static class PeriodDeriver
{
    public static void DeriveAll(F10ParsedData data)
    {
        DeriveDiff(data.Lyb, F10FieldMap.LybDiff);
        DeriveDiff(data.XjLlb, F10FieldMap.XjllbDiff);
        // zyzb / zcfzb / gbjg 无需推导
    }

    private static void DeriveDiff<T>(List<T> rows,
        (Func<T, double?> Get, Action<T, double?> Set)[] pairs) where T : class
    {
        for (int i = 0; i < rows.Count; i++)
        {
            var e = rows[i];
            var d = (DateOnly)typeof(T).GetProperty("ReportDate")!.GetValue(e)!;
            int q = d.Month / 3; // 03-31→1, 06-30→2, 09-30→3, 12-31→4
            T? prev = i > 0 ? rows[i - 1] : null;
            bool adjacent = prev != null &&
                (DateOnly)typeof(T).GetProperty("ReportDate")!.GetValue(prev)! is { } pd &&
                pd.Year == d.Year && pd.Month / 3 == q - 1;

            foreach (var (get, set) in pairs)
            {
                var cur = get(e);
                if (q == 1)
                {
                    set(e, cur); // Q1 单季 = Q1 累计
                }
                else if (adjacent)
                {
                    var pv = get(prev!);
                    set(e, cur.HasValue && pv.HasValue ? cur - pv : null);
                }
                else
                {
                    set(e, null); // 上一期缺失或跨年/跨季不连续，单季不可得
                }
            }
        }
    }
}
