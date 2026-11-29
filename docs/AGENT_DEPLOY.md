# Agent 一键部署手册

本文档供 AI 助手按步执行 TdxSharp.Api 的全新部署。**执行前必须先向用户收集部署参数**（见 §0），凭据类信息不得写入本文档、不得写入任何提交、执行输出中应脱敏显示。

构建发布在开发机完成，其余步骤通过 SSH 在目标服务器执行（建议用 SSH 库，例如 paramiko）。

---

## §0 部署前必须向用户询问的信息

开始任何操作前，逐项询问用户（一次性汇总提问即可）：

| 编号 | 参数 | 占位符 | 说明 |
| --- | --- | --- | --- |
| 1 | 服务器地址 | `{{SERVER}}` | 目标服务器 IP 或域名 |
| 2 | SSH 端口 | `{{SSH_PORT}}` | 默认 22 |
| 3 | SSH 用户名 | `{{SSH_USER}}` | 通常为 root |
| 4 | SSH 密码或密钥路径 | `{{SSH_SECRET}}` | 二选一；密码方式建议 paramiko 直连 |
| 5 | API 监听端口 | `{{API_PORT}}` | 默认 8090 |
| 6 | MariaDB 部署形态 | `{{DB_MODE}}` | `docker`（推荐）/ `native` |
| 7 | MariaDB 端口 | `{{DB_PORT}}` | docker 形态推荐 3307 |
| 8 | MariaDB root 密码 | `{{DB_PASSWORD}}` | 用于建库与 ConnStr 注入 |
| 9 | 部署根目录 | `{{DEPLOY_DIR}}` | 默认 `/srv/tdxsharp-api` |
| 10 | 是否对接 TSP | `{{TSP_ENABLE}}` | 是则附 TSP 数据目录路径 |

**凭据处理纪律**：密码只保存在服务器的 appsettings.json 与 agent 的本次会话内存中；不写入本仓库任何文件；终端回显时脱敏（如 `***`）。

## §1 预检（目标服务器）

逐项执行并确认：

```bash
# 1. 系统与架构
uname -m                       # 期望 x86_64
cat /etc/os-release | head -2
# 2. 端口占用
ss -tlnp | grep ':{{API_PORT}}\b'        # 应无监听（全新部署）
ss -tlnp | grep ':{{DB_PORT}}\b'         # docker 形态应无监听；已有则询问是否复用
# 3. docker 可用性（DB_MODE=docker 时）
docker --version && systemctl is-active docker
# 4. 磁盘空间
df -h /srv | tail -1           # 需 ≥ 2G（发布产物 ~500M + 数据库数据）
```

任一预检不过 → 停止并报告用户，不要擅自换方案。

## §2 构建发布（开发机）

```bash
cd <TdxSharp 仓库根目录>
dotnet publish src/TdxSharp.Api/TdxSharp.Api.csproj \
  -c Release -r linux-x64 --self-contained true -o publish_linux
# 编译必须 0 error；随后打包
tar czf /tmp/tdxsharp_deploy.tar.gz -C . publish_linux
```

## §3 数据库部署（按 {{DB_MODE}} 分支）

### 分支 docker

```bash
docker run -d --name tdx-mariadb \
  -p {{DB_PORT}}:3306 \
  -e MARIADB_ROOT_PASSWORD={{DB_PASSWORD}} \
  -v /srv/mariadb-data:/var/lib/mysql \
  --restart unless-stopped \
  mariadb:11
sleep 10
mysql -h127.0.0.1 -P{{DB_PORT}} -uroot -p{{DB_PASSWORD}} -e "SELECT 1"   # 校验连通
```

### 分支 native

```bash
apt update && apt install -y mariadb-server
systemctl enable --now mariadb
mysql -e "SET PASSWORD FOR 'root'@'localhost' = PASSWORD('{{DB_PASSWORD}}'); FLUSH PRIVILEGES;"
# 如需与 ConnStr 端口一致，改 /etc/mysql/mariadb.conf.d/50-server.cnf 的 port 后重启
```

### 建库（两分支相同）

```bash
mysql -h127.0.0.1 -P{{DB_PORT}} -uroot -p{{DB_PASSWORD}} \
  -e "CREATE DATABASE IF NOT EXISTS cw_f10 DEFAULT CHARSET utf8mb4 COLLATE utf8mb4_general_ci;"
```

建表：完整 DDL 见仓库 `docs/F10_FINANCE.md` 附录（六张表）；执行后再进入 §5。**首次全量灌数据**在 §6 服务启动后执行（§6.3）。

## §4 发布与配置注入（目标服务器）

```bash
mkdir -p {{DEPLOY_DIR}}
tar xzf /tmp/tdxsharp_deploy.tar.gz -C /tmp
cp -r /tmp/publish/* {{DEPLOY_DIR}}/
```

写入 `{{DEPLOY_DIR}}/appsettings.json`（注意 `{{DB_PORT}}`/`{{DB_PASSWORD}}` 用 §0 收集值）：

```json
{
  "Logging": { "LogLevel": { "Default": "Information", "Microsoft.AspNetCore": "Warning" } },
  "AllowedHosts": "*",
  "F10Finance": {
    "Enabled": true,
    "TqlexBaseUrl": "http://static.tdx.com.cn:7615",
    "ConnStr": "Server=127.0.0.1;Port={{DB_PORT}};Database=cw_f10;User=root;Password={{DB_PASSWORD}};CharSet=utf8mb4",
    "Parallelism": 4,
    "DailyScanTime": "21:00"
  }
}
```

**立即备份**（后续更新部署从这里恢复配置）：

```bash
cp -r {{DEPLOY_DIR}} {{DEPLOY_DIR}}.bak.$(date +%m%d)
```

## §5 systemd 服务

写 `/etc/systemd/system/tdxsharp-api.service`：

```ini
[Unit]
Description=TdxSharp.Api (TDX market data HTTP API)
After=network.target docker.service

[Service]
Type=simple
WorkingDirectory={{DEPLOY_DIR}}
ExecStart={{DEPLOY_DIR}}/TdxSharp.Api
Restart=on-failure
Environment=ASPNETCORE_URLS=http://0.0.0.0:{{API_PORT}}
Environment=DOTNET_SYSTEM_NET_DISABLEIPV6=1

[Install]
WantedBy=multi-user.target
```

写 drop-in `/etc/systemd/system/tdxsharp-api.service.d/pool.conf`：

```ini
[Service]
Environment=TDX_POOL_SIZE=160
Environment=TDX_POOL_PER_HOST=40
Environment=TDX_HIST_GATE_MS=150
```

启用：

```bash
systemctl daemon-reload && systemctl enable --now tdxsharp-api
sleep 8 && systemctl is-active tdxsharp-api    # 期望 active
```

## §6 首次灌数据与验证

### 6.1 冒烟验证（全部必须通过）

```bash
curl -s http://127.0.0.1:{{API_PORT}}/healthz                        # {"status":"ok"}
curl -s http://127.0.0.1:{{API_PORT}}/api/debug/pool                 # 连接池节点列表
curl -s "http://127.0.0.1:{{API_PORT}}/api/instruments?asset_type=stock" | head -c 200
curl -s "http://127.0.0.1:{{API_PORT}}/v1/exchanges/SH/instruments?type=stock" | head -c 200
```

### 6.2 首次全量灌库（约 2 小时，后台运行）

```bash
curl -s -X POST "http://127.0.0.1:{{API_PORT}}/api/f10/collect-all"
# 进度查询（rows_in_db / symbols_in_db 持续增长即正常）
curl -s "http://127.0.0.1:{{API_PORT}}/api/f10/progress"
```

灌库完成判据：`symbols_in_db ≥ 5500`、`latest_report_date` 为最近报告期。

### 6.3 灌库完成后的功能复验

```bash
curl -s "http://127.0.0.1:{{API_PORT}}/api/financial?symbols=600519.SH&table=metrics" | head -c 300
# ↑ period_end 为真实报告期、指标非空 = F10 库生效
curl -s "http://127.0.0.1:{{API_PORT}}/api/adj_factor?symbol=600519.SH" | head -c 200
# ↑ {"symbol":...,"trade_date":...,"ex_factor":...,"event_status":"event"}
```

## §7 TSP 对接（若 {{TSP_ENABLE}} = 是）

1. 把仓库 `deploy/tdxsharp.yaml` 复制到 TSP 数据目录 `data/data_sources/tdxsharp.yaml`
2. TSP 设置 `tickflow_base_url = http://{{SERVER}}:{{API_PORT}}`（个股维表走 tickflow 兼容路由）
3. TSP 财务数据源偏好选 `tdxsharp`；在 TSP 面板触发一次标的维表同步，验证 parquet 的 `total_shares` 覆盖率 ≈ 100%

## §8 失败处置

| 阶段 | 症状 | 处置 |
| --- | --- | --- |
| §2 | 编译报错 | 报告用户，不部署 |
| §3 | 端口冲突 | 询问用户换端口或复用既有实例 |
| §5 | 启动即退 | `journalctl -u tdxsharp-api -n 50` 定位；多为配置 JSON 语法或端口占用 |
| §6 | financial 全 NULL | 检查 ConnStr 是否注入成功、库是否可达 |
| §6 | adj_factor 慢 | 正常：首次约 1 秒入缓存，6 小时内毫秒级 |
| 更新部署 | 财务字段全 NULL | **忘记恢复 appsettings.json**——从 `{{DEPLOY_DIR}}.bak.*` 恢复并重启 |

## §9 更新部署（存量环境）

与本文档差异仅在 §4：

```bash
systemctl stop tdxsharp-api && sleep 2
tar xzf /tmp/tdxsharp_deploy.tar.gz -C /tmp && cp -r /tmp/publish/* {{DEPLOY_DIR}}/
cp {{DEPLOY_DIR}}.bak.<备份目录>/appsettings.json {{DEPLOY_DIR}}/appsettings.json   # ★ 必做
systemctl start tdxsharp-api && sleep 8 && systemctl is-active tdxsharp-api
# 复跑 §6.1 冒烟
```

数据库与 systemd 不需要重做。
