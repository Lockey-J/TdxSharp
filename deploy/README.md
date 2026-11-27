# TdxSharp.Api 部署说明

## 当前部署（2026-11-21）

- **服务器**: Debian 13 x86_64 @ 192.168.0.22
- **部署路径**: `/opt/tdxsharp-api`（自包含发布，无需 .NET 运行时）
- **服务**: systemd `tdxsharp-api.service`，监听 `0.0.0.0:8090`，开机自启、崩溃自动重启
- **验证**: 服务器本地与局域网 `http://192.168.0.22:8090` 均返回真实行情

## 端点一览（响应包装 `{"ok":true,"data":[...]}`）

| 端点 | 参数 | 说明 |
|------|------|------|
| GET /healthz | - | 健康检查 |
| GET /api/instruments | asset_type=stock/etf/index | 代码表（symbol 格式 600000.SH） |
| GET /api/daily | symbol, start_time?, end_time? | 日线全量（API 内自动分页） |
| GET /api/realtime | symbols=600519.SH,000001.SZ | 实时快照（支持批量） |
| GET /api/depth5 | symbols=... | 五档盘口 asks/bids |
| GET /api/minute | symbol, date?(yyyy-MM-dd) | 1 分钟 OHLC（分笔合成，date 空=当日） |
| GET /api/financial | symbols=... | 财务信息 |
| GET /api/adj_factor | symbol | 纯乘法复权因子（送转精确） |

## 运维命令（服务器上）

```bash
systemctl status tdxsharp-api     # 查看状态
journalctl -u tdxsharp-api -f     # 看日志
systemctl restart tdxsharp-api    # 重启
```

## TSP（tick-stock-panel）对接

使用 `deploy/tsp-datasource.yaml`：TSP 界面「自定义数据源」导入该 YAML，
或放到 TSP 的 `DATA_DIR/custom_providers/`。字段名已按 TSP 契约命名，
基本无需 field_map。分钟线建议开启限频（YAML 已配 rpm）。

## 重新部署

```bash
cd src/TdxSharp.Api
dotnet publish -c Release -r linux-x64 --self-contained true -o ./publish
# 打包上传到 /opt/tdxsharp-api 覆盖，然后 systemctl restart tdxsharp-api
```
