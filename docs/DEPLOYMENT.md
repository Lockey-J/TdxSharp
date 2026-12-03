# TdxSharp.Api 部署指南

目标环境：Linux x64（Debian/Ubuntu 实测），自包含发布，目标机**无需安装 .NET SDK/运行时**。

部署形态：`/srv/tdxsharp-api` + systemd 服务 `tdxsharp-api`，API 监听 8090。

---

## 1. 构建发布（开发机，Windows/Linux 均可）

```bash
cd TdxSharp
dotnet publish src/TdxSharp.Api/TdxSharp.Api.csproj \
  -c Release -r linux-x64 --self-contained true -o publish_linux
```

打包传输：

```bash
tar czf tdxsharp_deploy.tar.gz -C . publish_linux
scp tdxsharp_deploy.tar.gz root@<服务器>:/tmp/
```

## 2. MariaDB 安装（F10 财务库）

二选一。推荐 Docker 方式（隔离、升级方便）。

### 方式 A：Docker 容器（当前生产采用）

```bash
docker run -d --name tdx-mariadb \
  -p 3307:3306 \
  -e MARIADB_ROOT_PASSWORD=<root密码> \
  -v /srv/mariadb-data:/var/lib/mysql \
  --restart unless-stopped \
  mariadb:11
```

- 宿主机端口映射 `3307 → 容器内 3306`
- 数据落盘 `/srv/mariadb-data`，容器重建不丢数据

### 方式 B：宿主机原生安装（Debian/Ubuntu）

```bash
apt update && apt install -y mariadb-server
systemctl enable --now mariadb
mysql_secure_installation   # 设置 root 密码等
```

原生安装默认监听 3306；如需与文档端口一致，在 `/etc/mysql/mariadb.conf.d/50-server.cnf` 中把 `port` 改为 `3307` 后 `systemctl restart mariadb`。

### 建库建表

```bash
mysql -h127.0.0.1 -P3307 -uroot -p<root密码>
```

```sql
CREATE DATABASE IF NOT EXISTS cw_f10 DEFAULT CHARSET utf8mb4 COLLATE utf8mb4_general_ci;
```

数据表（`cw_zyzb`/`cw_zcfzb`/`cw_lyb`/`cw_xjllb`/`cw_gbjg`/`cw_field_dict`）的完整建表 SQL 见 [F10_FINANCE.md](F10_FINANCE.md) 附录。表结构由 EF Core 实体（`Modules/F10Finance/Storage/Entities/*.cs`）定义。

首次无表时的初始化方式（任选其一）：

1. 手动执行 F10_FINANCE.md 附录中的建表 SQL；
2. 在开发机写一个一次性脚本调用 `F10DbContext.Database.EnsureCreated()` 建表。

首次灌数据：服务启动后 `POST /api/f10/collect-all`（后台约 2 小时跑完全市场 5 表）。

## 3. 发布目录与配置

```bash
mkdir -p /srv/tdxsharp-api
tar xzf /tmp/tdxsharp_deploy.tar.gz -C /tmp
cp -r /tmp/publish/* /srv/tdxsharp-api/
```

写入配置 `nano /srv/tdxsharp-api/appsettings.json`：

```json
{
  "Logging": { "LogLevel": { "Default": "Information", "Microsoft.AspNetCore": "Warning" } },
  "AllowedHosts": "*",
  "F10Finance": {
    "Enabled": true,
    "TqlexBaseUrl": "http://static.tdx.com.cn:7615",
    "ConnStr": "Server=127.0.0.1;Port=3307;Database=cw_f10;User=root;Password=<root密码>;CharSet=utf8mb4",
    "Parallelism": 4,
    "DailyScanTime": "21:00"
  }
}
```

> 首次部署在这一步注入 `ConnStr`；**此文件是部署的核心状态，更新发布时必须保留**（见第 5 节）。

## 4. systemd 服务

`/etc/systemd/system/tdxsharp-api.service`：

```ini
[Unit]
Description=TdxSharp.Api (TDX market data HTTP API)
After=network.target docker.service

[Service]
Type=simple
WorkingDirectory=/srv/tdxsharp-api
ExecStart=/srv/tdxsharp-api/TdxSharp.Api
Restart=on-failure
Environment=ASPNETCORE_URLS=http://0.0.0.0:8090
Environment=DOTNET_SYSTEM_NET_DISABLEIPV6=1

[Install]
WantedBy=multi-user.target
```

连接池调优 drop-in `/etc/systemd/system/tdxsharp-api.service.d/pool.conf`（实时池 80 槽是扫描迁入后的配置）：

```ini
[Service]
Environment=TDX_POOL_SIZE=160
Environment=TDX_POOL_PER_HOST=40
Environment=TDX_RT_POOL_SIZE=80
Environment=TDX_RT_PER_HOST=4
Environment=TDX_HIST_GATE_MS=150
```

全市场实时快照扫描 drop-in `.../sweep.conf`（决定 realtime / realtime_all 时效）：

```ini
[Service]
Environment=TDX_SWEEP_INTERVAL_MS=500     # 扫描周期，下限 300；最差时效 ≈ 周期 + 一轮耗时
Environment=TDX_SWEEP_PARALLELISM=45      # 70 批分 2 波，每台节点约 2.1 并发（最优档，70 反而更差）
Environment=TDX_SWEEP_BATCH=80            # 每次批量报价股数，上限 80（单帧上限）
Environment=TDX_SWEEP_POOL=rt             # rt(实时池 80 槽，默认) / main(主池 160 槽)
# Environment=TDX_SWEEP_FORCE=1           # 仅测试：非盘中强制扫描，生产禁止
```

扫描走 rt 池的原因（2026-12-03 盘中实测，500ms 周期）：

| 池 | 并发 | last_ms p50 | p90 | max | 超周期率 |
|---|---|---|---|---|---|
| 主池 160 | 34 | 151 | 808 | 1547 | 41% |
| rt 池 80 | 45 | 318 | 494 | 576 | 8%（负载平稳时段）|
| rt 池 80 | 45 | 438 | 890 | 1201 | 51%（full_minute 高峰时段）|

主池会被 TSP `full_minute` 的全市场请求（每秒 1-2 个 100 只请求，服务端再 fanout）
挤占 slot，长尾 1.5s；rt 池长尾明显更短。注意两池共用 Hosts.All 中的 20 台节点，
分钟轮高峰时 rt 池同样会被拖慢——这是上游总吞吐限制，不是池配置问题。

启用：

```bash
systemctl daemon-reload
systemctl enable --now tdxsharp-api
sleep 8 && systemctl is-active tdxsharp-api   # 期望 active
```

每日盘前自动重启（可选，清缓存保毫秒级实时）：

```bash
crontab -e
# 06:30 重启（重启后自动预热：建连 + 维表，约 19 秒就绪）
30 6 * * * systemctl restart tdxsharp-api
```

分钟缓存（`/api/minute`、`/api/full_minute`）容量与命中率：

```ini
[Service]
Environment=TDX_MINUTE_CACHE_MAX=8000        # 条目上限，默认 8000（全市场 5400 + 历史窗口）
Environment=TDX_MINUTE_TODAY_TTL_MS=8000     # 当日 TTL（交易中），须 > TSP 修复轮间隔
Environment=TDX_MINUTE_FANOUT=64             # 单请求内标的并发
# Environment=TDX_MINUTE_CACHE=0             # 仅压测：完全绕过缓存
```

`curl -s http://127.0.0.1:8090/api/debug/minutecache` 可看命中率/条目数/淘汰数/当前时段。
判定：稳态 `hit_rate` 应 >95%、`evicted` 不持续增长。命中率低通常是容量不足，
或请求形态（裸码 / 带后缀 / 窗口）产生了两套缓存键。

注意容量曾固定 3000（< 全市场 5400）且按写入时间淘汰，结果当日条目被自己的
一轮全市场轮询挤掉，表现为"缓存好像没生效、每请求 300ms+"。

日K分页页间间隔（`/api/daily`、`/api/kline_qfq`、`/api/kline_hfq`、除权因子落库共用）：

```ini
[Service]
Environment=TDX_KLINE_PAGE_DELAY_MS=30       # 默认 30，页间等待（日K全量分页）
```

原默认 250ms 来自早期"每分页新拨一条连接"被服务器判为异常会话而踢线，配套还有
`SendAsync` 重试兜底。连接池复用长连接后实测 32 并发预建连接下 0ms 也零失败
（96 只 × 4 页 / 384 请求全通过），30ms 只作为节流余量。

拉满 8 页（`start_time=2000-01-01`，约 6300 根）的实测对比：

| 接口 | 250ms | 30ms |
|---|---|---|
| `/api/daily` | 1974ms | **632ms** |
| `/api/kline_qfq` | 1997ms | **655ms** |
| 除权因子落库（4966 只） | 247s | **64s** |

## 5. 更新部署流程（含关键教训）

```bash
# 1. 停服
systemctl stop tdxsharp-api && sleep 2
# 2. 解包覆盖
tar xzf /tmp/tdxsharp_deploy.tar.gz -C /tmp && cp -r /tmp/publish/* /srv/tdxsharp-api/
# 3. ★ 恢复配置 —— cp 覆盖会把 appsettings.json 换成脱敏模板（ConnStr 为空），
#    F10 读库会静默失效：财务字段全 NULL、扫描清单为空、数据库未初始化告警。
cp /srv/tdxsharp-api.bak.<备份目录>/appsettings.json /srv/tdxsharp-api/appsettings.json
# 4. 启动
systemctl start tdxsharp-api && sleep 8 && systemctl is-active tdxsharp-api
```

> 首次部署完成后，建议把 `/srv/tdxsharp-api` 备份为 `/srv/tdxsharp-api.bak.<日期>`（含注入好 ConnStr 的 appsettings.json），此后每次更新部署都从这里恢复配置。

## 6. 部署验证清单

```bash
curl -s http://127.0.0.1:8090/healthz                                  # {"status":"ok"}
curl -s http://127.0.0.1:8090/api/debug/pool                           # 连接池各节点
curl -s "http://127.0.0.1:8090/api/financial?symbols=600519.SH&table=metrics" | head -c 300
# ↑ period_end 应为真实报告期且指标非空（F10 库生效的标志）
curl -s "http://127.0.0.1:8090/api/adj_factor?symbol=600519.SH"        # 4 字段契约
curl -s http://127.0.0.1:8090/api/f10/progress                          # 库覆盖 rows_in_db/symbols_in_db
curl -s "http://127.0.0.1:8090/v1/exchanges/SH/instruments?type=stock" | head -c 300
# ↑ ext 应含 tick_size/limit_up/limit_down（股本字段启动 90 秒后由 enrich 循环补齐）
```

全市场数据就绪时间：服务启动后预热约 19 秒（建连 + 维表）；维表股本 enrich 约 2 分钟内完成；除权因子按请求惰性缓存。

## 7. TSP 对接

1. `deploy/tdxsharp.yaml` → TSP 的 `data/data_sources/tdxsharp.yaml`（声明式数据源）
2. TSP 面板/`secrets.json` 设置 `tickflow_base_url = http://<tdxapi>:8090`
3. 财务数据源偏好选择 `tdxsharp`；触发一次标的维表同步与财务同步

对接零改 TSP 上游代码：维表经 tickflow SDK 兼容路由，财务/除权经声明式数据源 YAML 映射。

## 8. 常见问题

| 现象 | 根因 | 处置 |
| --- | --- | --- |
| 财务字段全 NULL | appsettings.json 被 cp 覆盖，ConnStr 丢失 | 恢复备份配置并重启 |
| `F10 扫描: 股票清单为空` | 维表行形态变更后 Bridge 取字段方式未同步（见 `Composition/F10SymbolProviderBridge.cs`） | 保持字典/反射双兼容 |
| 测试页某接口 `Unexpected end of JSON input` | 参数绑定失败返回 400 空 body | 检查参数类型与取值范围 |
| 首个请求慢 | 连接池/缓存冷启动 | 启动预热自动完成；除权因子首个约 1 秒后进入 6 小时缓存 |
