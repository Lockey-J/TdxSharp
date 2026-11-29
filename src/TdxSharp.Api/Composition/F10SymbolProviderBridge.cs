using TdxSharp.Api.Modules.F10Finance;
using TdxSharp.Api.Services;

namespace TdxSharp.Api.Composition;

/// <summary>
/// 组合根桥接：用 MarketDataService 的全市场代码表给 F10 采集提供股票清单。
/// 放在 Composition 目录（不进 Modules/F10Finance/）——F10 模块自身只依赖
/// IF10SymbolProvider 接口，不与行情模块产生编译耦合。
/// </summary>
public sealed class MarketDataF10SymbolProvider(MarketDataService svc) : IF10SymbolProvider
{
    public async Task<List<string>> GetSymbolsAsync(CancellationToken ct)
    {
        var list = await svc.GetInstrumentsAsync("stock", ct);
        var codes = new List<string>(list.Count);
        foreach (var o in list)
        {
            // 维表行已是 Dictionary<string,object?> 形态(携 ext); 反射路径兼容旧匿名对象
            string? code = o switch
            {
                Dictionary<string, object?> d when d.TryGetValue("code", out var v) => v as string,
                _ => o?.GetType().GetProperty("code")?.GetValue(o) as string,
            };
            if (!string.IsNullOrEmpty(code) && code.Length == 6 && code.All(char.IsAsciiDigit))
                codes.Add(code);
        }
        return codes.Distinct().OrderBy(x => x).ToList();
    }
}
