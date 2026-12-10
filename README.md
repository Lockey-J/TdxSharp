# TdxSharp.Api — 通达信协议免费行情服务

本项目基于 [injoyai/tdx](https://github.com/injoyai/tdx)（Go 实现）的 **C# 移植实现**，并在此基础上扩展完成了**通达信财务数据接口**：实现全市场全期财务数据获取与本地落盘（MariaDB），补齐了通达信协议客户端的财务能力空白。

面向 [tick-stock-panel](https://github.com/shy3130/tick-stock-panel) 提供免费、免鉴权的 A 股行情数据源，同时兼容 tickflow SDK 请求形态作为 tick-stock-panel 的行情后端。

- 监听端口：`http://0.0.0.0:8090`
- 快速测试首页：浏览器打开 `http://<host>:8090/`（全部端点可视化测试，六大分组）
- 部署文档：[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)
- Agent 一键部署：[docs/AGENT_DEPLOY.md](docs/AGENT_DEPLOY.md)
- F10 财务模块细节：[docs/F10_FINANCE.md](docs/F10_FINANCE.md)

## 核心能力

| 数据集 | 端点 | 说明 |
| --- | --- | --- |
| 实时行情 | `/api/realtime`、`/api/realtime_all` | 五档合并快照；全市场快照由盘中 0.5 秒扫描轮实时组装（股票 + 官方交易所指数），盘外定格收盘并落盘复用 |
| 日线 | `/api/daily` | 全量历史，API 内自动分页 |
| 分钟线 | `/api/minute` | 分笔成交合成 OHLC；支持单日与起止区间 |
| 分时 | `/api/history_minute` | 价格快照序列（非 OHLC） |
| 五档盘口 | `/api/depth5` | 买一至买五 / 卖一至卖五 |
| 复权 | `/api/kline_qfq`、`/api/kline_hfq` | 仿射复权，对齐通达信桌面端 |
| 除权因子 | `/api/adj_factor` | 契约 `cn.equity.ex-factor.events.v1`：`symbol/trade_date/ex_factor/event_status(event|no_events)`，支持区间过滤、内存缓存（冷路径约 1 秒，命中 7-50ms）、429 限流带 `retry_after` |
| 财务五表 | `/api/financial` | tick-stock-panel 五表契约（metrics/income/balance_sheet/cash_flow/shares）；**F10 本地库全期历史优先**（每股多行），协议快照兜底；报告期规范化到季末 |
| 个股维表 | `/v1/exchanges/{SH\|SZ\|BJ}/instruments` | tickflow SDK 兼容路由；`ext` 携带 listing_date/total_shares/float_shares/tick_size/limit_up/limit_down（股本 enrich 循环低频补齐） |
| 维表直查 | `/api/instruments?asset_type=stock\|index\|etf` | 三类维表独立查询（股票 5586 / 指数 1674 / ETF 2599 只），磁盘缓存秒回 |
| 扩展行情 | `/api/ex/*`（markets/instruments/quote/bars/minute/trade） | 7727 通道（期货/港股/外盘），独立连接池 20 槽；52 个市场 |
| F10 财务采集 | `/api/f10/*` | TQLEX 直连采集 5 表落库 MariaDB；每日 21:00 自动增量扫描 + 手动触发 |

除权因子数据集与同花顺（fuyao）官方数据做过逐点对比：64 个共有事件 0 实质差异（41 完全一致，其余为万分位级公式精度差）。

## 架构要点

- **连接池**：到通达信服务器的长连接池（`TDX_POOL_SIZE=160` / `TDX_POOL_PER_HOST=40`，多服务器负载均衡），per-slot 锁并行建连；扩展行情（7727）独立连接池（`TDX_EX_POOL_SIZE=20`，防泄露模式与主池一致）
- **后台循环**：
  - 全市场快照扫描循环（0.5 秒一轮，`TDX_SWEEP_INTERVAL_MS` 可调，盘中分钟线聚合与 realtime_all 实时组装的数据底座）
  - 个股维表股本 enrich 循环（启动 90 秒后首轮 + 每日 06:40，逐股 FinanceInfo 补上市日期/总股本/流通股本，全市场约 2 秒）
  - F10 财务增量扫描（每日 21:00，比对 TQLEX 披露差异补采落库）
- **缓存**：维表（24 小时内存 + 磁盘 `cache/instruments_{stock,index,etf}.json` 三类，miss 时先读盘秒回，成功刷新后落盘）、财务 F10 库直读、除权事件（6 小时）、全市场快照（盘中 9:15-15:05 由 0.5 秒扫描轮实时组装，TTL 250ms；盘外数据定格于收盘，缓存 2 秒过期走内存合并，周末/开市前复用落盘的收盘快照 `cache/realtime_closed.json`）、名称索引（6 分钟惰性重建）、分钟线（盘中 60 秒 / 盘后冻结 24 小时）
- **timestamp 规则**：盘中（9:15-15:05）timestamp 为抓取时刻；非盘中统一取盘中最后一次快照时刻（`/api/realtime`、`/api/realtime_all`、`/api/depth5` 同一规则），避免盘外拉取把 K线/分时时间轴标成请求时刻
- **数据契约对齐 tick-stock-panel**：除权因子 `cn.equity.ex-factor.events.v1`、财务五表 canonical 列、维表 Instrument+ext

## 配置

**appsettings.json**

```json
{
  "F10Finance": {
    "Enabled": true,
    "TqlexBaseUrl": "http://static.tdx.com.cn:7615",
    "ConnStr": "Server=127.0.0.1;Port=3307;Database=cw_f10;User=root;Password=<密码>;CharSet=utf8mb4",
    "Parallelism": 4,
    "DailyScanTime": "21:00"
  }
}
```

> ⚠️ 部署更新（cp 覆盖发布产物）会把 `ConnStr` 覆盖为空模板，**每次部署后必须恢复备份的 appsettings.json**，否则 F10 读库静默失效（财务字段全空、扫描清单为空）。

**systemd 环境变量**（`/etc/systemd/system/tdxsharp-api.service.d/pool.conf`）

```ini
[Service]
Environment=ASPNETCORE_URLS=http://0.0.0.0:8090
Environment=DOTNET_SYSTEM_NET_DISABLEIPV6=1
Environment=TDX_POOL_SIZE=160
Environment=TDX_POOL_PER_HOST=40
Environment=TDX_HIST_GATE_MS=150
```

## 数据库（MariaDB）

F10 财务库 `cw_f10`（端口 3307，Docker 容器 `tdx-mariadb` 或宿主机 MariaDB 均可）：

- 建库建表 SQL 见 [docs/F10_FINANCE.md](docs/F10_FINANCE.md) §附录
- 表：`cw_zyzb`（主要指标）/ `cw_zcfzb`（资产负债）/ `cw_lyb`（利润）/ `cw_xjllb`（现金流）/ `cw_gbjg`（股本）/ `cw_field_dict`（字段字典）
- 首次全量灌库：`POST /api/f10/collect-all`（约 2.8 万请求，并发 4，约 2 小时，后台运行）
- 库规模参考：`cw_zyzb` 约 31.9 万行 / 5586 只股票（96 个报告期）

## tick-stock-panel 对接（零改上游代码）

上游项目：[shy3130/tick-stock-panel](https://github.com/shy3130/tick-stock-panel)

1. 把 `deploy/tdxsharp.yaml` 放到 tick-stock-panel 的 `data/data_sources/`（声明式数据源，覆盖 7 类数据集）
2. tick-stock-panel 设置里把 `tickflow_base_url` 指向 `http://<tdxapi>:8090`（个股维表经 tickflow SDK 兼容路由同步）
3. 财务数据源偏好选 `tdxsharp`

tick-stock-panel 上游代码不需要任何修改；升级 tick-stock-panel 时只要 tickflow SDK 契约不变即继续工作。

## 运维备忘

- 部署后必查：`/healthz`、`/api/financial`（F10 库值非空）、`/api/f10/progress`（覆盖 5586+）
- 股票清单消费者（F10 扫描）依赖维表行 `code` 字段——维表行形态变更时需同步检查 `Composition/F10SymbolProviderBridge.cs`
- `SendParallelAsync` 的 action 返回集合会被展开为多行，单结果请用元组包装

## 致谢

- [injoyai/tdx](https://github.com/injoyai/tdx) —— 本项目的通达信协议客户端基于该 Go 项目的 C# 移植实现，协议解析（行情/代码表/除权 GBBQ/分笔）与连接管理大量参考其设计
- 在其行情能力之上，本项目新增了**通达信 F10 财务数据接口**（TQLEX 直连采集 + 解析 + 落库），实现了全市场全期财务数据的获取与本地落盘（MariaDB，五表 × 96 报告期 × 5586 只），并对外提供 tick-stock-panel 五表契约的财务查询服务
