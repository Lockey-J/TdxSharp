using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pomelo.EntityFrameworkCore.MySql.Infrastructure;
using TdxSharp.Api.Modules.F10Finance.Storage;
using TdxSharp.Api.Modules.F10Finance.Tqlex;

namespace TdxSharp.Api.Modules.F10Finance;

/// <summary>
/// F10Finance 模块入口（独立于 MarketDataService 模块，仅组合根注册一次）：
/// builder.Services.AddF10Finance(builder.Configuration);
/// app.MapF10Endpoints();
/// </summary>
public static class F10FinanceModule
{
    public static IServiceCollection AddF10Finance(this IServiceCollection services, IConfiguration cfg)
    {
        services.Configure<F10Options>(cfg.GetSection("F10Finance"));
        services.AddHttpClient("Tqlex", c =>
        {
            var baseUri = cfg["F10Finance:TqlexBaseUrl"] ?? "http://static.tdx.com.cn:7615";
            c.BaseAddress = new Uri(baseUri.TrimEnd('/') + "/");
            c.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddSingleton<TqlexClient>();
        services.AddSingleton<F10CollectorState>();

        var connStr = cfg["F10Finance:ConnStr"] ?? "";
        if (!string.IsNullOrWhiteSpace(connStr))
        {
            services.AddDbContext<F10DbContext>(o => o.UseMySql(
                connStr, new MariaDbServerVersion(new Version(10, 11)),
                my => my.EnableRetryOnFailure(2)));
            services.AddScoped<F10BulkWriter>();
            services.AddSingleton<IF10SymbolProvider, DbF10SymbolProvider>();
            services.AddSingleton<IF10FinanceReader, F10FinanceReader>();
        }
        else
        {
            // 未配置 ConnStr：注册占位 DbContext 仅避免 DI 缺失报错，采集端点会显式报"未配置"
            services.AddDbContext<F10DbContext>(o => o.UseMySql(
                "Server=localhost;Port=3306;Database=cw_f10;User=placeholder;Password=placeholder",
                new MariaDbServerVersion(new Version(10, 11))));
            services.AddScoped<F10BulkWriter>();
            services.AddSingleton<IF10SymbolProvider, DbF10SymbolProvider>();
            services.AddSingleton<IF10FinanceReader, NullF10FinanceReader>();
        }

        // 单实例注册: 端点 [FromServices] 与托管调度共用同一实例
        // (AddHostedService 只注册 IHostedService, 端点解析不到具体类型)
        services.AddSingleton<F10CollectorService>();
        services.AddHostedService(sp => sp.GetRequiredService<F10CollectorService>());
        return services;
    }
}
