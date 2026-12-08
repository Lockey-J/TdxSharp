using TdxSharp.Protocol;
using TdxSharp.Protocol.Models;
using TdxSharp;
using TdxSharp.Api.Services;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TdxSharp.Api.Services;
using TdxSharp.Api.Composition;
using TdxSharp.Api.Modules.F10Finance;

var builder = WebApplication.CreateBuilder(args);

// 线程池最小线程数(2026-11-30): 默认最小=CPU核数, 大量并发 socket 操作时
// 线程注入速率(~1/秒)跟不上 → worker/IO 线程饥饿 → 新连接在 accept 层被 RST
// (curl 0.1s HTTP=000 而应用 12s 后才完成处理的秒断形态)。
System.Threading.ThreadPool.SetMinThreads(200, 200);
builder.Services.AddSingleton<MarketDataService>();
// F10Finance 独立采集模块（每日 21:00 增量扫描披露，见 docs/F10_FINANCE.md）
builder.Services.AddF10Finance(builder.Configuration);
// F10 股票清单用全市场代码表（组合根桥接，F10 模块本身不依赖行情模块）
builder.Services.AddSingleton<IF10SymbolProvider, MarketDataF10SymbolProvider>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    // TSP 契约（plugin-development.md「缺字段与空数据」）: 接口不提供的字段必须
    // 返回 None（显式出现在响应里），缺失字段被 TSP field_map 映射为 null 列。
    // 不能用 WhenWritingNull 忽略 null——否则财务 sponsor_share/revenue_yoy 等
    // 可空字段从响应中消失，TSP 侧整列为空（2026-11-25 实测踩坑）。
});
var app = builder.Build();

// ---------- HTTP 请求日志（排查问题用）----------
// 所有 /api 请求记录: 方法、路径、查询串、状态码、耗时。
// 慢请求(>20s)与 5xx 升级为 Warning——盘中 realtime_all 全市场拉取
// 正常耗时 30-60s，超时/限流时会体现在这里。
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await next();
        }
        finally
        {
            sw.Stop();
            var httpLogger = context.RequestServices
                .GetRequiredService<ILoggerFactory>().CreateLogger("TdxSharp.Api.Http");
            var slow = sw.ElapsedMilliseconds > 20_000;
            var level = context.Response.StatusCode >= 500 || slow
                ? LogLevel.Warning
                : LogLevel.Information;
            httpLogger.Log(level,
                "{Method} {Path}{Query} -> {StatusCode} in {ElapsedMs}ms",
                context.Request.Method, context.Request.Path,
                context.Request.QueryString, context.Response.StatusCode,
                sw.ElapsedMilliseconds);
        }
    }
    else
    {
        await next();
    }
});

// 首页：端点文档（浏览器直接访问 http://host:8090 可见）
app.MapGet("/", () => Results.Text("""
    <!DOCTYPE html>
    <html lang="zh"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
    <title>TdxSharp.Api 快速测试</title>
    <style>
      :root{color-scheme:light dark}
      body{font-family:system-ui,"Segoe UI",sans-serif;max-width:1280px;margin:0 auto;padding:0 16px;line-height:1.55;background:#f1f5f9;color:#0f172a}
      header{position:sticky;top:0;z-index:10;background:#f1f5f9ee;backdrop-filter:blur(6px);border-bottom:1px solid #e2e8f0;padding:10px 0 8px}
      h1{margin:0;font-size:18px;display:inline}
      .sub{color:#64748b;font-size:12.5px;margin:4px 0 6px}
      .nav{display:flex;flex-wrap:wrap;gap:6px}
      .nav a{font-size:12px;padding:3px 10px;border-radius:999px;background:#e2e8f0;color:#334155;text-decoration:none}
      .nav a:hover{background:#cbd5e1}
      section{margin-top:22px}
      section>h2{font-size:15px;margin:0 0 10px;padding-left:8px;border-left:4px solid #2563eb;color:#1e293b}
      .grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(560px,1fr));gap:12px}
      .card{background:#fff;border:1px solid #e2e8f0;border-radius:10px;padding:12px 14px;box-shadow:0 1px 2px rgba(0,0,0,.04);display:flex;flex-direction:column}
      .card h3{font-size:14px;margin:0 0 2px;display:flex;gap:8px;align-items:baseline;flex-wrap:wrap}
      .card h3 code{font-size:11px;color:#94a3b8;font-weight:400}
      .desc{font-size:12px;color:#64748b;margin:0 0 8px}
      .row{display:flex;flex-wrap:wrap;gap:6px;align-items:flex-end}
      .field{display:flex;flex-direction:column;font-size:11.5px;gap:2px}
      .field label{color:#475569}
      input,select{padding:5px 8px;border:1px solid #cbd5e1;border-radius:6px;font-size:12.5px;min-width:110px;background:#fff;color:#0f172a}
      button{padding:6px 14px;border:0;border-radius:6px;background:#2563eb;color:#fff;font-size:12.5px;cursor:pointer}
      button:hover{background:#1d4ed8} button:disabled{background:#94a3b8;cursor:wait}
      pre{background:#0f172a;color:#e2e8f0;padding:8px 10px;border-radius:8px;font-size:11.5px;overflow:auto;max-height:300px;margin:8px 0 0;white-space:pre-wrap;word-break:break-all}
      .ok{color:#16a34a;font-weight:600}.bad{color:#dc2626;font-weight:600}.slow{color:#d97706;font-weight:600}
      .meta{font-size:11.5px;color:#64748b;margin:6px 0 0;word-break:break-all}
      footer{margin:28px 0 18px;font-size:12px;color:#94a3b8}
      @media (prefers-color-scheme:dark){
        body{background:#0b1220;color:#e2e8f0}header{background:#0b1220ee;border-color:#1e293b}
        .nav a{background:#1e293b;color:#cbd5e1}.nav a:hover{background:#334155}
        section>h2{color:#e2e8f0}
        .card{background:#111a2e;border-color:#1e293b}input,select{background:#0b1220;color:#e2e8f0;border-color:#334155}
        pre{background:#060b18}footer{color:#475569}
      }
    </style></head>
    <body>
    <header>
      <h1>📈 TdxSharp.Api 快速测试</h1>
      <p class="sub">symbol 格式 <code>600519.SH / 000001.SZ / 920001.BJ</code> · 响应格式 <code>{"ok":true,"data":[...]}</code> · 点击分组跳转</p>
      <nav class="nav" id="nav"></nav>
    </header>
    <main id="sections"></main>
    <footer>提示：realtime_all 为全市场快照（约 30-90 秒，60 秒缓存）；minute/history_minute 日期为空取当日；count 为每只取末尾 N 根（full_minute 增量轮用）；financial 支持五表选择与 latest 参数；非交易日返回空数组。</footer>
    <script>
    const EP = [
      // —— 行情数据 ——
      {group:"行情数据", name:"实时行情 realtime", desc:"五档合并快照，支持逗号分隔批量", path:"/api/realtime",
       params:[{key:"symbols",label:"代码(批量逗号分隔)",val:"600519.SH,000001.SZ",w:240}]},
      {group:"行情数据", name:"五档盘口 depth5", desc:"买一至买五 / 卖一至卖五，支持批量", path:"/api/depth5",
       params:[{key:"symbols",label:"代码(批量逗号分隔)",val:"600519.SH",w:240}]},
      {group:"行情数据", name:"日线 daily", desc:"全量历史，API 内自动分页", path:"/api/daily",
       params:[{key:"symbol",label:"代码",val:"600519.SH"},
               {key:"start_time",label:"开始日期(可选)",type:"date",val:""},
               {key:"end_time",label:"结束日期(可选)",type:"date",val:""}]},
      {group:"行情数据", name:"1 分钟线 minute", desc:"分笔合成 OHLC；日期为空取当日，也支持起止区间；count 只留尾 N 根", path:"/api/minute",
       params:[{key:"symbol",label:"代码",val:"600519.SH"},
               {key:"date",label:"日期(可选)",type:"date",val:""},
               {key:"start_time",label:"开始(可选)",type:"date",val:""},
               {key:"end_time",label:"结束(可选)",type:"date",val:""},
               {key:"count",label:"尾N根(可选)",type:"number",val:""}]},
      {group:"行情数据", name:"全量分钟 full_minute", desc:"TSP full_minute 数据集专用端点：仅当日、批量代码；count 只留尾 N 根（增量轮），不传=全天 240 根（修复轮）", path:"/api/full_minute",
       params:[{key:"symbol",label:"代码(批量逗号分隔)",val:"600519.SH,000001.SZ,300750.SZ",w:300},
               {key:"date",label:"日期(仅今日)",type:"date",val:""},
               {key:"start_time",label:"窗口起(今日)",type:"date",val:""},
               {key:"end_time",label:"窗口终(今日)",type:"date",val:""},
               {key:"count",label:"尾N根(可选)",type:"number",val:"3"}]},
      {group:"行情数据", name:"分时图 history_minute", desc:"价格快照序列（非 OHLC）；日期为空取当日", path:"/api/history_minute",
       params:[{key:"symbols",label:"代码",val:"600519.SH"},
               {key:"date",label:"日期(可选)",type:"date",val:""}]},
      {group:"行情数据", name:"复权因子 adj_factor", desc:"cn.equity.ex-factor.events.v1: symbol/trade_date/ex_factor/event_status(event|no_events), 支持区间", path:"/api/adj_factor",
       params:[{key:"symbol",label:"代码",val:"600519.SH"},
               {key:"start_time",label:"开始(可选)",type:"date",val:""},
               {key:"end_time",label:"结束(可选)",type:"date",val:""}]},
      {group:"行情数据", name:"前复权日线 kline_qfq", desc:"仿射复权，对齐通达信桌面端", path:"/api/kline_qfq",
       params:[{key:"symbol",label:"代码",val:"600519.SH"},
               {key:"start_time",label:"开始日期",type:"date",val:"2026-01-01"},
               {key:"end_time",label:"结束日期(可选)",type:"date",val:""}]},
      {group:"行情数据", name:"后复权日线 kline_hfq", desc:"同上，后复权", path:"/api/kline_hfq",
       params:[{key:"symbol",label:"代码",val:"600519.SH"},
               {key:"start_time",label:"开始日期",type:"date",val:"2026-01-01"},
               {key:"end_time",label:"结束日期(可选)",type:"date",val:""}]},
      {group:"行情数据", name:"集合竞价 call_auction", desc:"逐笔集合竞价（9:15-9:25）", path:"/api/call_auction",
       params:[{key:"symbols",label:"代码",val:"600519.SH"}]},
      {group:"行情数据", name:"全市场快照 realtime_all", desc:"全部 A 股一次返回（慢，60 秒缓存）", path:"/api/realtime_all", params:[]},
      {group:"行情数据", name:"代码表 instruments", desc:"按类型过滤股票/ETF/指数", path:"/api/instruments",
       params:[{key:"asset_type",label:"类型",type:"select",val:"stock",opts:["stock","etf","index"]}]},
      // —— 财务 F10 ——
      {group:"财务 F10", name:"财务五表 financial", desc:"TSP 五表契约(metrics/income/balance_sheet/cash_flow/shares)，F10 库全期历史", path:"/api/financial",
       params:[{key:"symbols",label:"代码",val:"600519.SH",w:200},
               {key:"table",label:"表",type:"select",val:"metrics",opts:["metrics","income","balance_sheet","cash_flow","shares"]},
               {key:"latest",label:"仅最新(latest)",type:"select",val:"",opts:["","true","false"]}]},
      {group:"财务 F10", name:"F10 公司资料目录 company", desc:"分类目录（公司概况/财务分析…）", path:"/api/company",
       params:[{key:"symbol",label:"代码",val:"600519.SH"}]},
      {group:"财务 F10", name:"F10 文件内容 company_content", desc:"按文件名取 F10 正文分段", path:"/api/company_content",
       params:[{key:"symbol",label:"代码",val:"600519.SH"},
               {key:"filename",label:"文件名",val:"",w:180},
               {key:"start",label:"起始偏移(可选)",type:"number",val:""},
               {key:"length",label:"长度(可选)",type:"number",val:""}]},
      {group:"财务 F10", name:"F10·TQLEX 原始探测", desc:"通达信 F10 财务接口直连（不落库，看返回结构）", path:"/api/f10/tqlex",
       params:[{key:"symbol",label:"代码",val:"600519.SH"},
               {key:"table",label:"表",type:"select",val:"zyzb",opts:["zyzb","zcfzb","lyb","xjllb","gbjg"]}]},
      {group:"财务 F10", name:"F10·单股采集落库", desc:"5 表全量采集并 upsert 到 cw_f10（POST，幂等）", path:"/api/f10/collect",
       method:"POST",
       params:[{key:"__path",label:"代码",val:"600519.SH",w:200}],
       buildPath:(p)=>{const s=p["__path"].trim();return "/api/f10/collect/"+encodeURIComponent(s);}},
      {group:"财务 F10", name:"F10·手动增量扫描", desc:"全市场扫披露差异并补采（与每日21:00定时同逻辑，POST）", path:"/api/f10/scan",
       method:"POST", params:[]},
      {group:"财务 F10", name:"F10·全市场重采", desc:"后台强制全量重采 5 表（POST，约2小时，慎点）", path:"/api/f10/collect-all",
       method:"POST", params:[]},
      {group:"财务 F10", name:"F10·采集进度", desc:"调度状态/计数/库内覆盖（每日21:00自动）", path:"/api/f10/progress", params:[]},
      {group:"财务 F10", name:"F10·单股整期查询", desc:"单股单表全部报告期（报告期降序）", path:"/api/f10/zyzb/600519",
       buildPath:(p)=>"/api/f10/"+p["__table"]+"/"+encodeURIComponent(p["__symbol"])+(p["limit"]?("?limit="+p["limit"]):""),
       params:[{key:"__table",label:"表",type:"select",val:"zyzb",opts:["zyzb","zcfzb","lyb","xjllb","gbjg"]},
               {key:"__symbol",label:"代码",val:"600519.SH"},
               {key:"limit",label:"limit(可选)",type:"number",val:""}]},
      {group:"财务 F10", name:"F10·横截面查询", desc:"全市场某报告期（走 idx_rd 二级索引）", path:"/api/f10/zyzb",
       buildPath:(p)=>"/api/f10/"+p["__table"]+"?date="+encodeURIComponent(p["date"])+(p["limit"]?("&limit="+p["limit"]):""),
       params:[{key:"__table",label:"表",type:"select",val:"zyzb",opts:["zyzb","zcfzb","lyb","xjllb","gbjg"]},
               {key:"date",label:"报告期",type:"date",val:"2026-09-30"},
               {key:"limit",label:"limit(可选)",type:"number",val:""}]},
      {group:"财务 F10", name:"F10·解析诊断 debug-parse", desc:"TQLEX 拉取→解析→字段映射中间态（不落库）", path:"/api/f10/debug-parse/600519.SH",
       buildPath:(p)=>"/api/f10/debug-parse/"+encodeURIComponent(p["__symbol"]),
       params:[{key:"__symbol",label:"代码",val:"600519.SH",w:200}]},
      // —— 板块与配置 ——
      {group:"板块与配置", name:"板块成分 blocks", desc:"block 文件 + tdxzs 回填指数代码", path:"/api/blocks",
       params:[{key:"file",label:"板块文件",type:"select",val:"block_gn.dat",opts:["block_gn.dat","block_zs.dat","block_fg.dat","block_hy.dat","block.dat"]}]},
      {group:"板块与配置", name:"zhb 配置解析", desc:"tdxzs/tdxbk/tdxhy/spblock/stat/stat2/xgsg/bjmore", path:"/api/zhb",
       params:[{key:"part",label:"配置项",type:"select",val:"tdxzs",opts:["tdxzs","tdxbk","tdxhy","spblock","stat","stat2","xgsg","bjmore"]}]},
      {group:"板块与配置", name:"zhb 原始文件 zhb_raw", desc:"按文件名返回 zhb.zip 内原始内容", path:"/api/zhb_raw",
       params:[{key:"file",label:"文件名",val:"tdxzs.cfg",w:200}]},
      // —— 扩展行情 ——
      {group:"扩展行情", name:"市场表 ex/markets", desc:"期货/港股/外盘市场列表（7727）", path:"/api/ex/markets", params:[]},
      {group:"扩展行情", name:"品种列表 ex/instruments", desc:"按市场拉品种代码表", path:"/api/ex/instruments",
       params:[{key:"market",label:"市场号",type:"number",val:"8"},
               {key:"start",label:"起始(可选)",type:"number",val:""},
               {key:"count",label:"数量(可选)",type:"number",val:"100"}]},
      {group:"扩展行情", name:"五档 ex/quote", desc:"单品种五档（原始报价单位）", path:"/api/ex/quote",
       params:[{key:"market",label:"市场号",type:"number",val:"8"},
               {key:"code",label:"代码",val:"IF2609"}]},
      {group:"扩展行情", name:"K线 ex/bars", desc:"category: 0日 1月 2周 3时 4分 5分5 6分15 7分30 8分60", path:"/api/ex/bars",
       params:[{key:"category",label:"周期",type:"number",val:"0"},
               {key:"market",label:"市场号",type:"number",val:"8"},
               {key:"code",label:"代码",val:"IF2609"},
               {key:"start",label:"起始(可选)",type:"number",val:""},
               {key:"count",label:"数量",type:"number",val:"50"}]},
      {group:"扩展行情", name:"分时 ex/minute", desc:"当日分时", path:"/api/ex/minute",
       params:[{key:"market",label:"市场号",type:"number",val:"8"},
               {key:"code",label:"代码",val:"IF2609"}]},
      {group:"扩展行情", name:"分笔 ex/trade", desc:"当日分笔成交", path:"/api/ex/trade",
       params:[{key:"market",label:"市场号",type:"number",val:"8"},
               {key:"code",label:"代码",val:"IF2609"}]},
      // —— tickflow 兼容 ——
      {group:"tickflow 兼容", name:"交易所表 /v1/exchanges", desc:"TSP tickflow SDK 兼容路由", path:"/v1/exchanges", params:[]},
      {group:"tickflow 兼容", name:"个股维表 instruments", desc:"SDK get_instruments 同款（含 ext 股本/上市日/涨跌停）", path:"/v1/exchanges/SH/instruments",
       buildPath:(p)=>"/v1/exchanges/"+p["__exchange"]+"/instruments"+(p["type"]?"?type="+p["type"]:""),
       params:[{key:"__exchange",label:"交易所",type:"select",val:"SH",opts:["SH","SZ","BJ"]},
               {key:"type",label:"类型(可选)",type:"select",val:"stock",opts:["stock","etf","index"]}]},
      // —— 调试 ——
      {group:"调试", name:"连接池状态 debug/pool", desc:"各连接服务器地址（负载均衡验证）", path:"/api/debug/pool", params:[]},
      {group:"调试", name:"连接池预热 pool_warmup", desc:"并行建连全部池连接", path:"/api/debug/pool_warmup", params:[]},
      {group:"调试", name:"历史分笔 debug/histtrade", desc:"单股历史分笔（原始协议）", path:"/api/debug/histtrade",
       params:[{key:"code",label:"代码(纯数字)",val:"600519"},
               {key:"date",label:"日期",type:"date",val:""}]},
      {group:"调试", name:"1m 原始K debug/kline1m", desc:"协议 1 分钟 K 原始数据", path:"/api/debug/kline1m",
       params:[{key:"symbol",label:"代码",val:"600519.SH"},
               {key:"count",label:"数量(可选)",type:"number",val:""}]},
      {group:"调试", name:"编码探测 debug/codepage", desc:"代码表原文编码诊断（start=行偏移, SZ 全表约 5 万行）", path:"/api/debug/codepage",
       params:[{key:"exchange",label:"市场(0=SZ,1=SH)",type:"number",val:"1"},
               {key:"start",label:"起始偏移",type:"number",val:"0"}]},
      {group:"调试", name:"健康检查 healthz", desc:"存活探针", path:"/healthz", params:[]},
    ];

    const el = id => document.getElementById(id);
    // 按分组渲染 + 顶部导航
    const groups = [];
    EP.forEach(e => { if (!groups.includes(e.group)) groups.push(e.group); });
    el("nav").innerHTML = groups.map((g,i)=>`<a href="#g${i}">${g}</a>`).join("");
    el("sections").innerHTML = groups.map((g,gi) => `
      <section id="g${gi}">
        <h2>${g} <span style="font-size:11.5px;color:#94a3b8;font-weight:400">(${EP.filter(e=>e.group===g).length} 个端点)</span></h2>
        <div class="grid">
        ${EP.map((e,i)=>({e,i})).filter(x=>x.e.group===g).map(({e,i}) => `
          <div class="card">
            <h3>${e.name} <code>${e.path}</code></h3>
            <p class="desc">${e.desc}</p>
            <div class="row" id="row${i}">
              ${e.params.map(p => `<div class="field"><label>${p.label}</label>
                ${p.type==="select"
                  ? `<select id="p${i}_${p.key}">${p.opts.map(o=>`<option ${o===p.val?"selected":""}>${o}</option>`).join("")}</select>`
                  : `<input id="p${i}_${p.key}" type="${p.type||"text"}" value="${p.val||""}" style="min-width:${p.w||130}px">`}
              </div>`).join("")}
              <button onclick="test(${i},this)">⚡ 测试</button>
            </div>
            <div class="meta" id="meta${i}" hidden></div>
            <pre id="out${i}" hidden></pre>
          </div>`).join("")}
        </div>
      </section>`).join("");

    async function test(i, btn) {
      const e = EP[i];
      const vals = {};
      const qs = new URLSearchParams();
      e.params.forEach(p => {
        const v = el(`p${i}_${p.key}`).value.trim();
        vals[p.key] = v;
        if (v && !p.key.startsWith("__")) qs.set(p.key, v);
      });
      const url = e.buildPath ? e.buildPath(vals)
        : e.path + (qs.toString() ? "?" + qs.toString() : "");
      const method = e.method || "GET";
      btn.disabled = true; btn.textContent = "请求中…";
      const meta = el(`meta${i}`), out = el(`out${i}`);
      meta.hidden = false; out.hidden = false;
      meta.innerHTML = `<span class="slow">请求中…</span> <code style="font-size:11px">${method} ${url}</code>`;
      const t0 = performance.now();
      try {
        const r = await fetch(url, { method });
        const ms = Math.round(performance.now() - t0);
        const j = await r.json();
        // tickflow 兼容路由(/v1/*)按 SDK 契约无 ok 字段, 此时以 HTTP 200 为准
        const ok = r.status === 200 && (j.ok === undefined ? true : j.ok === true);
        const n = Array.isArray(j.data) ? `（${j.data.length} 条）` : "";
        meta.innerHTML = `${ok ? '<span class="ok">✔ 成功</span>' : '<span class="bad">✘ 失败</span>'}
          ${n} 耗时 ${ms}ms <code style="font-size:11px">${url}</code>`;
        let text = JSON.stringify(j, null, 2);
        if (text.length > 20000) text = text.slice(0, 20000) + "\n… (已截断，完整共 " + text.length + " 字符)";
        out.textContent = text;
      } catch (err) {
        const ms = Math.round(performance.now() - t0);
        meta.innerHTML = `<span class="bad">✘ 网络错误</span> 耗时 ${ms}ms · ${err}`;
        out.textContent = String(err);
      }
      btn.disabled = false; btn.textContent = "⚡ 测试";
    }
    </script></body></html>
    """, "text/html; charset=utf-8"));

// 统一响应包装：{"ok":true,"data":[...]} / {"ok":false,"error":"..."}
object Wrap(object? data) => new { ok = true, data };
object WrapError(string msg) => new { ok = false, error = msg };

// F10Finance 独立采集模块端点（/api/f10/*，每日 21:00 自动增量见 F10CollectorService）
app.MapF10Endpoints();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

// 连接池状态：各连接的服务器地址（负载均衡验证）
// debug: 实时池逐 slot 状态 —— 卡死时定位实时池专属故障(死连接/gate 排队/节点分布)
app.MapGet("/api/debug/rtpool", (MarketDataService svc) =>
{
    var rows = svc.RtPoolSnapshot();
    return Results.Ok(new { ok = true, total = rows.Count, slots = rows });
});

// debug: 线程池/运行时状态 —— 卡死时远程定位(线程饥饿/阻塞/队列)
app.MapGet("/api/debug/threads", () =>
{
    ThreadPool.GetMaxThreads(out var maxW, out var maxIO);
    ThreadPool.GetAvailableThreads(out var availW, out var availIO);
    ThreadPool.ThreadCount.GetHashCode();
    return Results.Ok(new
    {
        ok = true,
        thread_count = ThreadPool.ThreadCount,
        worker = new { max = maxW, available = availW, busy = maxW - availW },
        io = new { max = maxIO, available = availIO, busy = maxIO - availIO },
        pending_work_items = ThreadPool.PendingWorkItemCount,
        completed = ThreadPool.CompletedWorkItemCount,
    });
});

app.MapGet("/api/debug/pool", (MarketDataService svc) =>
{
    var keys = svc.PoolKeys();
    return Results.Ok(new { ok = true, servers = keys, distinct = keys.Distinct().Count() });
});

// debug: 单节点拨号压测 —— 并发拨 N 条连接(可选每连接发 quote 激活会话),
// 报告成功/拒绝分布。实测顺序拨 80 全成功, 并发拨+活跃会话才复现拒绝(瞬时建连速率限流)。
app.MapGet("/api/debug/dial-burst", async (string? host, int count, int? concurrency, bool? probe, CancellationToken ct) =>
{
    var target = string.IsNullOrWhiteSpace(host) ? Hosts.All[0] : host;
    var n = Math.Clamp(count, 1, 120);
    var conc = Math.Clamp(concurrency ?? 1, 1, 120);
    var doProbe = probe ?? false;
    var ok = 0;
    var fail = 0;
    int? firstFailAt = null;
    string? firstFailReason = null;
    var conns = new List<StConn>();
    var gate = new SemaphoreSlim(conc, conc);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var tasks = Enumerable.Range(1, n).Select(async i =>
    {
        await gate.WaitAsync(ct);
        try
        {
            var conn = await StConn.DialHostsAsync(new[] { target }, new ConnectionOptions
            {
                Redial = false,          // 压测要求精确计数: 失败不重试
                TimeoutMs = 8000,
            }).WaitAsync(TimeSpan.FromSeconds(12), ct);
            if (doProbe)
            {
                // 激活会话: 建连后发一次批量 quote(触发服务器对活跃会话的限流判定)
                await conn.GetQuoteAsync(new[] { "600519" })
                    .WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            lock (conns) { conns.Add(conn); }
            Interlocked.Increment(ref ok);
        }
        catch (Exception e)
        {
            var f = Interlocked.Increment(ref fail);
            lock (conns) { }
            firstFailAt ??= i;
            firstFailReason ??= e.Message;
        }
        finally
        {
            gate.Release();
        }
    }).ToArray();
    await Task.WhenAll(tasks);
    sw.Stop();
    foreach (var conn in conns)
    {
        try { conn.Dispose(); } catch { /* 压测连接用完即弃 */ }
    }
    return Results.Ok(new
    {
        ok = true,
        host = target,
        requested = n,
        concurrency = conc,
        probe = doProbe,
        succeeded = ok,
        rejected = fail,
        first_reject_at = firstFailAt,
        first_reject_reason = firstFailReason,
        elapsed_ms = sw.ElapsedMilliseconds,
    });
});

// instruments: 代码表
app.MapGet("/api/instruments", async (string? asset_type, MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        var data = await svc.GetInstrumentsAsync(asset_type ?? "stock", ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// ---------- tickflow SDK 兼容路由 (2026-11-27) ----------
//
// TSP 个股维表经 tickflow SDK 的 tf.exchanges.get_instruments(ex, instrument_type="stock")
// 拉取，SDK 硬编码请求 GET /v1/exchanges/{exchange}/instruments?type=stock 并读 response["data"]。
// 此前 tdxsharp 只有 /api/instruments，SDK 逐市失败仅 warning 不中断 → TSP 维表静默残缺(2826/5584)。
// 这里把 GetInstrumentsAsync 结果按 tickflow Instrument 契约
// (symbol/code/exchange/region/name/type/ext) 适配输出，TSP 的 tickflow_base_url 指向
// tdxsharp 即可直接同步到全量 5584 只。
string TfType(string assetType) => assetType switch
{
    "etf" => "etf",
    "index" => "index",
    _ => "stock",
};

// 维表行(字典)取字符串字段——行已从匿名对象改为 Dictionary 形态以携带 ext
static string RowStr(object row, string key) =>
    row is Dictionary<string, object?> d && d.TryGetValue(key, out var v)
        ? (string?)v ?? "" : "";

app.MapGet("/v1/exchanges", async (MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        var data = await svc.GetInstrumentsAsync("stock", ct);
        var byEx = new[] { "SH", "SZ", "BJ" }.Select(ex => new
        {
            exchange = ex,
            region = "CN",
            count = data.Count(x => RowStr(x, "exchange") == ex),
        }).ToList();
        return Results.Ok(new { data = byEx });
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

app.MapGet("/v1/exchanges/{exchange}/instruments",
    async (string exchange, string? type, MarketDataService svc, CancellationToken ct) =>
{
    if (exchange is not ("SH" or "SZ" or "BJ"))
    {
        return Results.Json(WrapError($"不支持的交易所 {exchange} (仅 SH/SZ/BJ)"), statusCode: 404);
    }
    try
    {
        var assetType = type switch
        {
            "etf" => "etf",
            "index" => "index",
            "stock" or null or "" => "stock",
            _ => "stock", // bond/fund 等暂由 stock 号段近似; TSP 仅用 stock
        };
        // 磁盘缓存优先: 全页拉取最长 180s, SDK 端 30s 超时 × 3 重试也扛不住,
        // 缓存由内存维表每次成功重建时落盘, 冷启动后首个扫描轮即就绪。
        // 2026-12-08 推广到 index/etf: 指数/ETF 网络拉取存在无界等待,
        // TSP 指数同步(type=index)此前每次都走网络 → 永久挂起拿不到数据。
        JsonNode? allNode = null;
        var diskJson = svc.TryGetInstrumentsDiskCacheJson(assetType);
        if (diskJson != null)
        {
            try
            {
                allNode = JsonNode.Parse(diskJson);
            }
            catch
            {
                // 缓存损坏 → 走实时
            }
        }
        if (allNode == null)
        {
            var all = await svc.GetInstrumentsAsync(assetType, ct);
            allNode = JsonSerializer.SerializeToNode(all);
        }
        var data = allNode!.AsArray()
            .Where(n => n is not null && (string?)n["exchange"] == exchange)
            .Select(n => n!)
            .Select(n => new
            {
                symbol = (string?)n["symbol"],           // 已是 601666.SH 形态
                code = (string?)n["code"],
                exchange = (string?)n["exchange"],
                region = (string?)n["region"] ?? "CN",
                name = (string?)n["name"],
                type = TfType(assetType),
                // TSP _flatten_instruments 从 ext 取 listing_date/total_shares/
                // float_shares/tick_size/limit_up/limit_down —— 直接透传维表行的 ext
                ext = n["ext"],
            })
            .ToList();
        return Results.Ok(new { data, count = data.Count, exchange });
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// daily: 日线
app.MapGet("/api/daily", async (string symbol, DateTime? start_time, DateTime? end_time,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol))
    {
        return Results.Json(WrapError("缺少 symbol"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetDailyAsync(symbol, start_time, end_time, ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// realtime: 实时行情（支持逗号分隔批量）
app.MapGet("/api/realtime", async (string symbols, MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbols))
    {
        return Results.Json(WrapError("缺少 symbols"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetRealtimeAsync(symbols.Split(','), ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// DEBUG: 单页代码表诊断（临时）
app.MapGet("/api/debug/codepage", async (byte exchange, int start, MarketDataService svc, CancellationToken ct) =>
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        // start 为 6 位代码数值(如 600000), int 承载; ushort 上限 65535 会让 ASP.NET
        // 绑定直接 400 空 body(fetch().json() 报 Unexpected end of JSON input)
        if (start < 0 || start > ushort.MaxValue)
        {
            return Results.Json(WrapError($"start 超出代码表范围(0~65535 之外的起始请改用 debug/codepage 的 code 模式): {start}"), statusCode: 400);
        }
        var resp = await svc.DebugCodePageAsync((Exchange)exchange, (ushort)start, ct);
        sw.Stop();
        return Results.Ok(new { ok = true, ms = sw.ElapsedMilliseconds, count = resp.Count, first = resp.List.FirstOrDefault()?.Symbol });
    }
    catch (Exception e)
    {
        sw.Stop();
        return Results.Ok(new { ok = false, ms = sw.ElapsedMilliseconds, error = e.Message, inner = e.InnerException?.Message });
    }
});

// realtime_all: 全市场实时快照（无参数，缓存 60 秒，TSP realtime 数据集契约）
app.MapGet("/api/realtime_all", async (MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        var data = await svc.GetRealtimeAllAsync(ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// depth5: 五档盘口

app.MapGet("/api/depth5", async (string symbols, MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbols))
    {
        return Results.Json(WrapError("缺少 symbols"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetDepth5Async(symbols.Split(','), ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// minute: 1 分钟线（由分笔成交合成，date 为空取当日）
// TSP YAML 源参数名映射: start_param=date, end_param=end。
// end 是 end_time 的别名——缺了它窗口终点绑定不上, 窗口模式退化为 date 单日模式,
// 曾导致"5 天同步只有窗口第一天落盘"。
// count: 每只只返回末尾 N 根(TSP full_minute 增量轮用, 传输量从 240 行降到 N 行)。
app.MapGet("/api/minute", async (string symbol, DateTime? date, DateTime? start_time, DateTime? end_time,
    DateTime? end, DateTime? start, int? count,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol))
    {
        return Results.Json(WrapError("缺少 symbol"), statusCode: 400);
    }
    try
    {
        // YAML end_param 风格 (date=窗口起点, end=窗口终点): 无 start_time/start 时
        // 把 date 提升为窗口起点, 否则窗口退化为终点单日
        var st = start_time ?? start;
        var et = end_time ?? end;
        if (st == null && et != null)
        {
            st = date;
        }
        var data = await svc.GetMinuteAsync(symbol, date, st, et, ct, count);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// full_minute: 全量分钟 —— TSP `full_minute` 数据集的专用端点（当日盘中专用）
//
// 与 /api/minute 的差别只在语义收敛, 数据通路完全一致:
//   1) 只接受当日: 修复轮/增量轮传的都是当日窗口(00:00-now), 历史补齐走 /api/minute,
//      避免 full_minute 数据集被误配成大窗口同步源 (一次传 15 交易日会拖长单请求);
//   2) count 显式可选: 增量轮传 count=3 → 每只尾 3 根 (240 行 → 3 行);
//      不传 = 全天 240 根 (修复轮幂等覆盖用)。
// 参数与 TSP yaml 对齐: symbols_param=symbol, start_param=start_time, end_param=end_time。
app.MapGet("/api/full_minute", async (string symbol, DateTime? date,
    DateTime? start_time, DateTime? end_time, int? count,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol))
    {
        return Results.Json(WrapError("缺少 symbol"), statusCode: 400);
    }

    var today = DateTime.Today;
    var st = start_time;
    var et = end_time;
    if (st.HasValue || et.HasValue)
    {
        var s = (st ?? et)!.Value.Date;
        var e = (et ?? st)!.Value.Date;
        if (s > e)
        {
            (s, e) = (e, s);
        }
        if (s < today || e > today)
        {
            return Results.Json(WrapError(
                $"full_minute 仅服务当日({today:yyyy-MM-dd})，历史窗口请用 /api/minute"),
                statusCode: 400);
        }
    }
    else if (date.HasValue && date.Value.Date != today)
    {
        return Results.Json(WrapError(
            $"full_minute 仅服务当日({today:yyyy-MM-dd})，历史日期请用 /api/minute"),
            statusCode: 400);
    }

    try
    {
        var data = await svc.GetMinuteAsync(symbol, date ?? today, st, et, ct, count);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// financial: 财务信息（table=metrics/income/balance_sheet/cash_flow/shares，与 TSP 财务表契约对齐）
app.MapGet("/api/financial", async (string symbols, string? table, string? latest,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbols))
    {
        return Results.Json(WrapError("缺少 symbols"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetFinancialAsync(symbols.Split(','),
            table ?? "metrics", ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// DEBUG: 历史分笔原始响应诊断（临时）
// date 可空（2026-12-03 修正）：首页调试卡片默认留空，非可空 DateTime 会让请求
// 变成 400 空响应体 —— 前端 r.json() 直接报 "Unexpected end of JSON input"。
// 缺省取最近交易日，保证卡片点开就有数据。
app.MapGet("/api/debug/histtrade", async (string code, DateTime? date, MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        var day = date ?? await svc.GetLatestTradeDayAsync(code, ct);
        // 协议 Frame 要求 yyyyMMdd 纯数字; 测试页习惯传 2026-11-27, 这里规范化
        var compact = day.ToString("yyyyMMdd");
        var i = TdxSharp.Protocol.Market.ParseInstrument(code);
        var f = TdxSharp.Protocol.Models.HistoryTradeMessage.Frame(compact, code, 0, 10);
        var raw = await svc.DebugSendAsync(f, ct);
        var resp = (TdxSharp.Protocol.Response?)raw;
        var data = resp?.Data ?? Array.Empty<byte>();
        return Results.Ok(new
        {
            ok = true,
            date = compact,
            dataLen = data.Length,
            headHex = Convert.ToHexString(data, 0, Math.Min(24, data.Length)),
            num = data.Length >= 2 ? BitConverter.ToUInt16(data, 0) : 0,
        });
    }
    catch (Exception e)
    {
        return Results.Ok(new { ok = false, error = e.Message, inner = e.InnerException?.Message });
    }
});

// DEBUG: 扩展行情连接状态（Connected/IsAlive/当前服务器/冷却）
app.MapGet("/api/debug/ex", (MarketDataService svc) => Results.Ok(svc.ExStatus()));

// DEBUG: 全市场快照扫描时效（周期/并发/每轮耗时/缓存最老年龄 → realtime 时效上限）
app.MapGet("/api/debug/sweep", (MarketDataService svc) => Results.Ok(svc.SweepStats()));

// DEBUG: 分钟缓存命中率/容量/时段(命中率低=容量不足或 key 口径不一致)
app.MapGet("/api/debug/minutecache", (MarketDataService svc) => Results.Ok(svc.MinuteCacheStats()));

// debug: 连接池占用/峰值。reset=1 时先清零峰值再返回，便于取区间峰值。
app.MapGet("/api/debug/poolstats", (int? reset, MarketDataService svc) =>
{
    if (reset == 1)
    {
        svc.ResetPoolPeak();
    }
    return Results.Ok(svc.PoolStats());
});

// debug: 分笔翻页压测(复刻盘中当日分支: 1800 笔/页 + 页间间隔)
app.MapGet("/api/debug/trade_stress", async (string symbols, int? interval_ms, int? max_pages,
    MarketDataService svc, CancellationToken ct) =>
{
    var list = symbols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (list.Length == 0)
    {
        return Results.Json(WrapError("缺少 symbols"), statusCode: 400);
    }
    if (list.Length > 64)
    {
        return Results.Json(WrapError("单次最多 64 只"), statusCode: 400);
    }
    try
    {
        var data = await svc.StressTradeAsync(list, interval_ms ?? 250, max_pages ?? 40, ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// debug: 连接池预热（并行建连全部 PoolSize 连接, 返回建连耗时分解）
app.MapGet("/api/debug/pool_warmup", async (MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        var data = await svc.WarmupPoolAsync(ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// debug: 1 分钟 K 直取探测（对齐 TdxQuant count 模式的前期验证, 之后可移除）
app.MapGet("/api/debug/kline1m", async (string symbol, int? count, MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol))
    {
        return Results.Json(WrapError("缺少 symbol"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetMinuteKlineProbeAsync(symbol, count ?? 800, ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// history_minute: 分时图（价格快照序列，date 为空取当日）
app.MapGet("/api/history_minute", async (string symbols, DateTime? date,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbols))
    {
        return Results.Json(WrapError("缺少 symbols"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetMinuteChartAsync(symbols, date, ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// kline_qfq / kline_hfq: 前/后复权日线（对齐通达信桌面端）
app.MapGet("/api/kline_qfq", async (string symbol, DateTime? start_time, DateTime? end_time,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol))
    {
        return Results.Json(WrapError("缺少 symbol"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetAdjustedKlineAsync(symbol, start_time, end_time, qfq: true, ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});
app.MapGet("/api/kline_hfq", async (string symbol, DateTime? start_time, DateTime? end_time,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol))
    {
        return Results.Json(WrapError("缺少 symbol"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetAdjustedKlineAsync(symbol, start_time, end_time, qfq: false, ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// call_auction: 集合竞价
app.MapGet("/api/call_auction", async (string symbols, MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbols))
    {
        return Results.Json(WrapError("缺少 symbols"), statusCode: 400);
    }
    try
    {
        var data = await svc.GetCallAuctionAsync(symbols, ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// company: F10 分类目录；company_content: F10 内容
app.MapGet("/api/company", async (string symbol, MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol))
    {
        return Results.Json(WrapError("缺少 symbol"), statusCode: 400);
    }
    try
    {
        return Results.Ok(Wrap(await svc.GetCompanyAsync(symbol, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});
app.MapGet("/api/company_content", async (string symbol, string filename, uint? start, uint? length,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(filename))
    {
        return Results.Json(WrapError("缺少 symbol 或 filename"), statusCode: 400);
    }
    try
    {
        return Results.Ok(Wrap(await svc.GetCompanyContentAsync(symbol, filename,
            start ?? 0, length ?? 30000, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// blocks: 板块成分（file 默认概念板块；block_zs/block_fg/block_hy/block.dat）
app.MapGet("/api/blocks", async (string? file, MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(Wrap(await svc.GetBlocksAsync(file ?? BlockConsts.BlockFileGN, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// zhb: 板块/配置数据解析（part=tdxzs/tdxbk/tdxhy/spblock/stat/stat2/xgsg/bjmore）；zhb_raw: 原始字节存在性
app.MapGet("/api/zhb", async (string part, MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(part))
    {
        return Results.Json(WrapError("缺少 part"), statusCode: 400);
    }
    try
    {
        return Results.Ok(Wrap(await svc.GetZhbPartAsync(part, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});
app.MapGet("/api/zhb_raw", async (string file, MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(Wrap(await svc.GetZhbRawAsync(file, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// ===== 扩展行情（期货/港股/外盘，7727）=====
app.MapGet("/api/ex/markets", async (MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(Wrap(await svc.GetExMarketsAsync(ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});
app.MapGet("/api/ex/instruments", async (byte? market, uint? start, ushort? count,
    MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(Wrap(await svc.GetExInstrumentsAsync(market ?? 0, start ?? 0, count ?? 100, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});
app.MapGet("/api/ex/quote", async (byte market, string code, MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(Wrap(await svc.GetExQuoteAsync(market, code, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});
app.MapGet("/api/ex/bars", async (byte category, byte market, string code, ushort? start, ushort? count,
    MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(Wrap(await svc.GetExBarsAsync(category, market, code,
            start ?? 0, count ?? 800, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});
app.MapGet("/api/ex/minute", async (byte market, string code, MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(Wrap(await svc.GetExMinuteAsync(market, code, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});
app.MapGet("/api/ex/trade", async (byte market, string code, MarketDataService svc, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(Wrap(await svc.GetExTradeAsync(market, code, ct)));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
});

// adj_factor: cn.equity.ex-factor.events.v1 契约（symbol/trade_date/ex_factor/event_status；
// 支持 start_time/end_time 区间过滤；过载时 429 + retry_after）
var AdjFactorGate = new SemaphoreSlim(80, 80); // 并发上限 80, 超出即 429
app.MapGet("/api/adj_factor", async (string symbol, DateTime? start_time, DateTime? end_time,
    MarketDataService svc, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(symbol))
    {
        return Results.Json(WrapError("缺少 symbol"), statusCode: 400);
    }
    // 轻量过载保护: 并发超限返回 429, 契约要求"通过错误中的 retry_after 传递有效等待时间"
    if (!await AdjFactorGate.WaitAsync(0, ct))
    {
        return Results.Json(
            new { ok = false, error = "过载限流, 请按 retry_after 等待后重试", retry_after = 1 },
            statusCode: 429);
    }
    try
    {
        var data = await svc.GetAdjFactorsAsync(symbol, start_time, end_time, ct);
        return Results.Ok(Wrap(data));
    }
    catch (Exception e)
    {
        return Results.Json(WrapError(e.Message), statusCode: 502);
    }
    finally
    {
        AdjFactorGate.Release();
    }
});

// 启动预热（fire-and-forget）: 服务启动 3 秒后后台并行建连 50 个 + 预热标的维表。
// 配合每日盘前自动重启（清缓存）实现无人值守: 重启 → 自动预热 → 全天实时请求毫秒级。
// 不阻塞服务启动; 失败不重试（下次请求会按需重建, 仅慢 20 秒）。
_ = Task.Run(async () =>
{
    try
    {
        await Task.Delay(3000); // 等 Kestrel 监听与日志系统就绪
        var svc = app.Services.GetRequiredService<MarketDataService>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await svc.WarmupPoolAsync(CancellationToken.None);
        app.Logger.LogInformation(
            "启动预热完成（建连+维表）, 耗时 {Ms}ms — 实时/分钟/日K 各端点已就绪",
            sw.ElapsedMilliseconds);
    }
    catch (Exception e)
    {
        app.Logger.LogWarning("启动预热失败（首次请求将按需重建）: {Msg}", e.Message);
    }
});

// 股本 enrich 循环（fire-and-forget）: 启动 90 秒后 + 每日 06:40, 逐股 FinanceInfo
// 补维表 ext 的 listing_date/total_shares/float_shares(TSP 契约字段)。
// 全市场 34 并发约 2-3 分钟, 完成后重烘维表缓存落盘; 失败不中断循环。
_ = Task.Run(async () =>
{
    try
    {
        var svc = app.Services.GetRequiredService<MarketDataService>();
        await svc.StartInstrumentsEnrichLoopAsync(app.Lifetime.ApplicationStopping);
    }
    catch (Exception e)
    {
        app.Logger.LogWarning("股本 enrich 循环退出: {Msg}", e.Message);
    }
});

// 除权因子落库循环（fire-and-forget）: 独立于 enrich 循环(否则 await 永不返回成死代码)。
// 首轮 150 秒后 + 每日 06:45, 全市场 GBBQ+日K → cache/adj_factor_events.json 落库。
_ = Task.Run(async () =>
{
    try
    {
        var svc2 = app.Services.GetRequiredService<MarketDataService>();
        await svc2.StartAdjFactorSyncLoopAsync(app.Lifetime.ApplicationStopping);
    }
    catch (Exception e)
    {
        app.Logger.LogWarning("除权因子落库循环启动失败: {Msg}", e.Message);
    }
});

app.Run();
