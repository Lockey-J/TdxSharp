# TdxSharp 转换计划

> 目标：将 [injoyai/tdx](https://github.com/injoyai/tdx) 的 `codex/dev-v2` 分支（Go 1.25，约 1.67 万行）移植为 C# / .NET 10 类库。
> 源分支克隆位于 `/tmp/tdx-v2`（参考用，不修改）。
> 进度状态：⬜ 未开始 / 🔶 进行中 / ✅ 已完成 / ⏸ 暂停

## 源项目架构（codex/dev-v2）

- **根包**（`github.com/injoyai/tdx/v2`）：
  - `client.go`：统一业务接口 `Client`（默认实现 `MarketClient`），按市场自动路由标准/扩展连接
  - `conn.go` / `conn_st.go`：标准行情连接 `StConn`（7709 端口）
  - `conn_ex.go`：扩展行情连接 `ExConn`（7727 端口，期货/港股/外盘）
  - `conn_query.go` / `conn_writer.go`：查询封装与帧写入
  - `context.go`：请求上下文、`query.go`：查询入口、`pool.go`：连接池
  - `dial.go`：拨号策略（遍历/随机/单点）、`hosts.go`：服务器列表
  - `volume.go`：成交量单位处理、`defaults.go`、`logger.go`（slog）
- **protocol/**：帧编解码（`frame.go`）、价格类型（`types_price.go`，int64 厘）、市场定义（`market.go`）、约 30 个报文模型（`model_*.go`）、GBK 编码处理（`encoding.go`）
- **extend/**：`metadata`（Codes/Gbbq/Workday 纯内存查询）、`pull`（行情拉取落库）、`export`（CSV）、`storage`（sqlite BarStore）、`httpserver`、`spider`、`model`
- **lib/**：`gbbq`（股本变迁）、`update`（定时工具）、`zip`
- **关键契约**：价格返回品种原币种/报价单位；成交量用最小单位（股/张）；`GetKline*` 自动识别指数；复权与通达信桌面端逐日对齐

## 阶段规划

### 阶段 0：项目骨架 ✅
- ✅ 解决方案 + 项目结构（src/TdxSharp + tests/TdxSharp.Tests，TdxSharp.slnx）
- ✅ PLAN.md / MEMORY.md 建立

### 阶段 1：协议基础层 ✅（Market 已完成）
对应 `protocol/` 基础文件：
- ✅ `Consts.cs` ← const.go（功能号常量）+ types_price.go（PriceLevel/PriceLevels 五档盘口）
- ✅ `Endian.cs` ← encoding.go（小端读写、Float32、GBK 解码，System.Text.Encoding.CodePages）
- ✅ `Frame.cs` ← frame.go（Frame 编码 / Response 解码 + zlib 解压 / ReadFrom 流读取，含长度防超限校验）
- ✅ `Consts.cs` 内 `WireDecoder` ← decode.go（变长整数 cutIntChecked/getData、线格式边界检查）
- ✅ `Market.cs` ← market.go + market/code.go（Exchange 枚举含 wire 市场号、ParseInstrument 多形式解析、AddPrefix 号段识别、IsStock/IsETF/IsIndex/IsConvertibleBond 分类；exchange 注册表路由等高级特性按需后补）
- ✅ 单元测试：57 个全部通过

### 阶段 2：报文模型层 🔶（第一批已完成）
- ✅ `Models/Kline.cs` ← model_kline.go 的 Kline 结构 + RisePrice/RiseRate/MaxDifference
- ✅ `Models/Message.cs` ← model_connect.go + model_count.go（Connect/Heart/Count 帧）
- ✅ `Models/Code.cs` ← model_code.go（代码表 29 字节条目解析）
- ✅ `Models/Quote.cs` ← model_quote.go（五档行情帧构建 + 变长整数解码）
- ✅ `Models/KlineMessage.cs` ← model_kline.go + time.go + market/period.go（周期常量 KlineType、请求帧 Frame/FrameCode、GetTime 压缩日期解码、Decode 厘差累加、指数涨跌家数、分钟量除 100/指数量 ×100、FixKlineTime 午休修正；Go 复杂的 InstrumentRules 换算简化为 KlineCache 三参数，阶段4 对齐）
- ✅ 测试总计 65 个全部通过
- ✅ 分时（Models/Minute.cs ← model_minute.go）
- ✅ 历史分时（Models/HistoryMinute.cs ← model_history_minute.go + market/session.go，含 TradingSession 时段推导）
- ✅ 实时/历史分笔 + 241 分钟线合并（Models/Trade.cs ← model_trade.go：Decode/DecodeHistory/SideVolumes/MergeKline/MergeKlines/klinesForDay/Minutes241 网格）
- ✅ 测试总计 79 个全部通过
- ✅ 股本变迁 gbbq（Models/Gbbq.cs ← model_gbbq.go：请求/解码/股本事件 Equity/除权除息 XRXD，含**完整复权算法**：仿射系数 mc、Factors 前后复权因子（日期位置复合、未来事件过滤、停牌缺口处理）、ApplyQFQ/ApplyHFQ、逢五进一到分）
- ✅ 集合竞价（Models/CallAuction.cs ← model_call_auction.go：16 字节/条，4 字节有符号未匹配量方向判断）
- ✅ 测试总计 89 个全部通过
- ✅ 财务/F10/板块/统计/新股（Models/Report.cs ← zhb 配置族；Models/Block.cs ← 板块二进制+财务；Models/Company.cs ← F10）
- ✅ 测试总计 101 个全部通过
- ⬜ 扩展行情模型（model_ex.go，期货/港股/外盘，7727 独立协议，体量 674 行）

### 阶段 3：连接与业务层 🔶（核心全部完成，双市场实盘验证）
- ✅ `Hosts.cs` ← hosts.go（沪/京/广/武 40 台标准服务器 + 9 台扩展 7727）
- ✅ `Connection.cs` ← conn.go（TcpClient、握手门控、心跳定时器、MsgID 响应关联、按 ID 缓存请求数据、断线事件+后台重连、超时控制）
- ✅ `StConn.cs` ← conn_st.go（标准行情业务连接：报价/K线/代码表/分时分笔/集合竞价/股本/财务/F10/板块/zhb.zip 分块下载/GetKlineDayAll 分页）
- ✅ `Protocol/Models/ExModels.cs` ← model_ex.go 全量（市场表/品种数量/品种列表/五档/K线/分时/历史分时/分笔/历史分笔/区间K线，帧前缀 0x01）
- ✅ `ExConn.cs` ← conn_ex.go（扩展行情连接：Setup 握手 + FrameCount 心跳 + 全部业务方法）
- ✅ `TdxClient.cs` ← client.go 简化版（按代码前缀自动路由标准/扩展连接，懒连接）
- ✅ `examples/TdxSharp.Demo` **双真实服务器冒烟测试通过**：
  - 标准行情：sz000001/sh600519 实时报价 + 茅台日线
  - 扩展行情：连接 7727 成功，**真实品种总数 110895**
- ✅ 测试总计 132 个全部通过（含 MockTcpServer 集成测试：握手/往返/超时/分块/分页/扩展行情解析）
- ⬜ 连接池 ← pool.go（当前 Lazy 单连接够用，按需后补）
- ⬜ 请求重试（DefaultRetry）与成交量精细换算（volume.go 完整 InstrumentRules，当前 KlineCache 三参数简化）
- ⬜ ExTradeTick 分市场成交性质解码（market.TradeNatureOf，当前简化按增仓判断）

### 阶段 4：复权与元数据 🔶（核心完成）
- ✅ 股本变迁解析 ← model_gbbq.go（GetGbbqAsync）
- ✅ 前/后复权算法 ← Factors/ApplyQFQ/ApplyHFQ（阶段2 完成，算法与通达信对齐）
- ⬜ gbbq 全市场拉取与本地缓存（sqlite）← lib/gbbq、extend/metadata
- ⬜ 交易日历/代码表内存查询对象

### 阶段 5：扩展层与示例 ⬜
- ✅ 示例 1 个：TdxSharp.Demo（实时报价 + K 线 + 扩展行情）
- ⬜ CSV 导出 ← extend/export
- ⬜ 行情拉取落库（SQLite BarStore）← extend/pull + storage
- ✅ HTTP 服务（对应 extend/httpserver）：TdxSharp.Api（Minimal API，7 端点按 TSP 契约暴露，MarketDataService 单例+信号量串行化）→ **已部署 Debian 13 @ 192.168.0.22:8090（systemd 自启动）**，局域网验证通过；TSP 对接 YAML 见 deploy/tsp-datasource.yaml

## 验收标准

1. `dotnet build` 零警告零错误
2. 帧编解码与 Go 原版测试数据一致（对照 protocol/*_test.go 的样例字节）
3. 能连接真实通达信服务器完成 GetQuote / GetKlineDay 往返
4. 复权结果与通达信桌面端日线逐日一致（抽查 sh600519、sz000001）

## 进度日志

| 日期 | 内容 |
|------|------|
| 2026-11-21 | 创建项目骨架与计划文件，完成源分支分析 |
| 2026-11-21 | 阶段1核心完成：Endian.cs / Frame.cs / Consts.cs（含 WireDecoder）+ 18 个测试全通过 |
| 2026-11-21 | 阶段1收尾 + 阶段2第一批：Market.cs（市场/代码解析）、Models（Kline/Connect/Count/Code/Quote），57 个测试全通过 |
| 2026-11-21 | 阶段2第二批：KlineMessage.cs（K线请求/解码/GetTime/午休修正），65 个测试全通过 |
| 2026-11-21 | 阶段2第三批：Minute/HistoryMinute/Trade（含 TradingSession、241 分钟线合并），79 个测试全通过 |
| 2026-11-21 | 阶段2第四批：Gbbq（含完整仿射复权算法）+ CallAuction，89 个测试全通过 |
| 2026-11-21 | 阶段2收尾 + 阶段3核心：Report/Block/Company 模型、Hosts、TdxConnection、StConn 业务连接，108 个测试全通过；**真实服务器冒烟测试通过**（实时报价/日线/市场数量）|
| 2026-11-21 | 阶段3完成：ExModels（扩展行情全量模型）、ExConn（7727 连接）、TdxClient（市场路由）；132 个测试全通过；**双真实服务器实盘验证**（标准行情报价/日线 + 扩展行情品种总数 110895）；核心库转换完成 |
| 2026-11-22 | **TSP 全套部署完成**：TdxSharp.Api 8090 + tick-stock-panel Docker 容器 3018（TickFlow_Stock_Panel，restart unless-stopped），容器→TdxSharp 数据链路验证通过；TSP 接入 TdxSharp 数据源：导入 deploy/tsp-datasource.yaml |
| 2026-11-22 | **TdxSharp 数据源接入 TSP 完成并端到端验证**：新增 /api/realtime_all（全市场快照 60s 缓存）、批量 symbol 支持、北交所代码表改走 zhb tdxbjmore、代码表分页死循环修复（退出条件对照 Go r.Count<size）、分页间隔 250ms 防踢线 + SendAsync 重试；TSP custom 数据源 tdxsharp 注册 7 数据集零错误，端到端 daily（双股票 10 行）/realtime（全市场 5584 行）验证通过 |
