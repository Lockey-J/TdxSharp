# TdxSharp 转换记忆

> 本文件记录转换过程中的关键决策、踩坑记录与源码对照索引，每完成一个阶段必须更新。
> 规则：先查此文件再动手，避免重复分析；有新结论立即回写。

## 关键决策

| 日期 | 决策 | 原因 |
|------|------|------|
| 2026-11-21 | 语言目标：C# / .NET 10（net10.0），SDK 10.0.300 | 用户指定，本机已装 |
| 2026-11-21 | 源版本：`codex/dev-v2` 分支（Go 模块 `github.com/injoyai/tdx/v2`），非 master | 用户指定 V2 |
| 2026-11-21 | 价格类型：`Price` 为 long（厘 = 元×1000），用 readonly struct + 显式转换封装 | 对齐 Go 版 int64 设计，避免浮点误差 |
| 2026-11-21 | GBK 编码：.NET Core 后默认不含 GBK，需 `CodePagesEncodingProvider` 注册（System.Text.Encoding.CodePages 包） | 通达信协议名称字段为 GBK |
| 2026-11-21 | 命名空间：`TdxSharp`，子命名空间 `TdxSharp.Protocol` 等 | C# 惯例，去掉下划线 |
| 2026-11-21 | 异步模型：Go 的同步阻塞请求 → C# `Task`/`async`，Socket 用 `NetworkStream` + `SocketAsyncEventArgs` 起步先简单实现 | 保持 API 现代化 |

## 源码对照索引（Go → C#）

| Go 文件（/tmp/tdx-v2） | C# 文件（src/TdxSharp） | 状态 |
|---|---|---|
| protocol/frame.go | Protocol/Frame.cs | ✅ |
| protocol/encoding.go | Protocol/Endian.cs | ✅ |
| protocol/const.go | Protocol/Consts.cs | ✅ |
| protocol/types_price.go | Protocol/Consts.cs（PriceLevel/PriceLevels） | ✅ |
| protocol/decode.go | Protocol/Consts.cs（WireDecoder） | ✅ |
| protocol/market.go + market/code.go | Protocol/Market.cs | ✅（exchange 注册表路由等高级特性按需后补） |
| protocol/model_connect.go + model_count.go | Protocol/Models/Message.cs | ✅ |
| protocol/model_code.go | Protocol/Models/Code.cs | ✅ |
| protocol/model_quote.go | Protocol/Models/Quote.cs | ✅ |
| protocol/model_kline.go（Kline 结构） | Protocol/Models/Kline.cs | ✅ |
| protocol/model_kline.go（帧/解码/GetTime/FixKlineTime） | Protocol/Models/KlineMessage.cs | ✅（InstrumentRules 完整换算简化为 KlineCache，阶段4 对齐） |
| protocol/model_minute.go | Protocol/Models/Minute.cs | ✅ |
| protocol/model_history_minute.go + market/session.go | Protocol/Models/HistoryMinute.cs（含 TradingSession） | ✅ |
| protocol/model_trade.go | Protocol/Models/Trade.cs | ✅（含 241 分钟线合并） |
| protocol/model_gbbq.go | Protocol/Models/Gbbq.cs | ✅（含完整复权算法） |
| protocol/model_call_auction.go | Protocol/Models/CallAuction.cs | ✅ |
| protocol/model_block/stat/tdxbk/spblock/xgsg.go | Protocol/Models/Report.cs | ✅ |
| protocol/model_block.go + model_finance.go | Protocol/Models/Block.cs | ✅ |
| protocol/model_company.go | Protocol/Models/Company.cs | ✅ |
| hosts.go / defaults.go | Hosts.cs | ✅ |
| conn.go | Connection.cs（TdxConnection） | ✅ |
| conn_st.go | StConn.cs | ✅ |
| model_ex.go | Protocol/Models/ExModels.cs | ✅（TradeNature 分市场解码简化） |
| conn_ex.go | ExConn.cs | ✅ |
| client.go 路由 | TdxClient.cs（简化版：按前缀路由+懒连接） | ✅ |
| pool.go / 请求重试 / volume.go 完整规则 | ⬜ 按需后补（Lazy 单连接够用） | ⬜ |
| lib/gbbq 缓存 / extend/metadata·pull·export·storage | ⬜ 阶段5 待做 | ⬜ |

## 扩展行情（7727）关键事实

- 与标准行情共用传输层（0xB1CB7400 响应帧+zlib），仅请求帧头前缀 0x01（标准 0x0C）
- 握手：FrameSetup（80 字节体，响应忽略）；心跳：FrameCount（品种数量请求）
- 品种数量在响应 [19:23]；市场表每项 64 字节（前 40 有效）；品种列表每项 64 字节
- 五档行情头部 14 字节后为字段区（5 价格+开仓+跳+量+内外盘+持仓+五档）
- K 线头部 18 字节（cnt 在 [18:20]）+ 每根 32 字节（日期 4 + 价格 4×f32 + position/trade u32 + 结算价 f32）；Amount = position 字段按 float32 重解释
- 分笔：原始整数价格尺度未确认，不可直接当元值
- **实盘验证**：真实 7727 服务器返回品种总数 110895（2026-11-21）

## 连接层关键事实

- 请求超时 Go 默认 2 秒（dialSt 的 wait timeout）；C# 默认 8 秒（ConnectionOptions.TimeoutMs）
- 响应按 MsgID 关联等待者；迟到/超时请求的响应直接丢弃；解析失败也要按帧头 MsgID 唤醒等待者报错
- 心跳：定时发 Heart 帧（无 MsgID 关联，响应被丢弃）；握手在连接建立后立即发且持写锁
- 报表文件分块：块大小 0x7530(30000)；block_*.dat 先查元信息(0x02C5)再下载，zhb.zip 等报表文件直接循环递增 offset 直到末块
- zhb.zip 内是标准 zip，用 ZipArchive 解压
- Mock 测试模式：TcpListener 读 12 字节请求头（长度在 [6:8]，MsgID 在 [1:5]，类型在 [10:12]）+ 变长数据体，按 MsgID 回帧头 0xB1CB7400 + 0x1C 成功码
| conn.go / conn_st.go | (阶段3) | ⬜ |
| client.go / query.go | (阶段3) | ⬜ |

## 协议关键事实（勿重复逆向）

- **K线请求帧数据域**（Go make(20+len(code))）：市场号(1) + 未知(1) + 代码(ASCII,6) + category(1) + 未知(1) + 未知(2) + start(2,LE) + count(2,LE) + 10 字节 0；单次 count ≤ 800
- **K线周期 category**：0=5分 1=15分 2=30分 3=60分 4=日2(量除100) 5=周 6=月 7=1分 8=1分2 9=日 10=季 11=年；日内=0~3,7,8
- **K线时间**：日+周期 = uint32 yyyymmdd 取 15:00；日内 = u16 压缩日期((v>>11)+2004, v%2048/100, v%2048%100) + u16 分钟数
- **K线价格厘差累加**：open/close/high/low 各为相对昨收的差值（厘），High=(open+last+high差)/1000——各字段独立计算，不叠加 close
- **K线成交量**：分钟/日2 周期 wire 值 ÷100（standardMinuteVolumeDivisor）；指数再 ×100（SharesPerLot=100）；日线股票保持手
- 指数 K 线每根多 2 个 uint16（上涨/下跌家数）
- **分时图**：每条 3 个变长数（价格厘/1000、未知、数量）；时间从 09:00 起步每分钟一条（Go 原样），index 120 跳过午休 2 小时
- **历史分时**：价格厘**差值累计** /100（注意是 100 不是 1000），时间由 TradingSession 推导（Domestic: Open=570/LunchStart=690/LunchEnd=780，首根 09:31，下午 index≥120 → 13:01 起）
- **分笔成交**：时间 u16 分钟数（<1440）；实时 5 变长字段（价格分差累计 /100、量、单数、状态、额外），历史 4 字段（Number 恒 0 不赋值）；价格除数标准市场=1；09:30:00 分笔按 Go 规则归入 09:31 分钟根
- **分笔分页**（对齐 Go GetMinuteTradeAll）：start 是**距最新的偏移**（start=0 取最新一页），start 递增往回翻，新页前插保持时间升序；实时页大小 1800、历史 2000；退出条件=本页返回数 < 页大小；盘中翻页会丢页间隔内新交易（协议特性，可接受）；页间 250ms 防踢线
- **241 分钟网格**：09:30 竞价 + 09:31-11:30（121 根）+ 13:01-15:00（120 根）
- **gbbq 条目布局**（29 字节）：[0]市场 [1-7]代码 [8-12]日期yyyymmdd(15:00) [12]类别 [13-29]数据体；count 在响应 [9-11]；类别 1=除权除息(4×float32: 分红/配股价/送转/配股)，11/12=缩股(第3个 float32)，13/14=权证(第1、3)，其余=4×float32×1e4（万股→股）
- **复权算法（仿射变换）**：price_adj = round_half_up(Mul*raw + Add)；m=(10+送转+配股)/10，c=(分红−配股*配股价)/10；QFQ 锚定最新日 A=1,B=0 自今向过去复合（A←A/m, B←B−A*c）；HFQ 由最早日 (A0,B0) 锚定 hfq=(qfq−B0)/A0；事件按日期位置施加（停牌缺口内多事件自动复合）；**必须丢弃 ex-day 晚于最新交易日的事件**（已公告未生效分红）；四舍五入逢五进一到分（非银行家舍入）
- **集合竞价**：16 字节/条（分钟 u16 + 价格 f32 + 匹配量 u32 + 未匹配量 i32 + 未知 + 秒）；未匹配量 4 字节有符号，正值=买盘排队/负值=卖盘排队，只读低 2 字节会截断翻转方向- **请求帧**（12 字节头 + 数据域）：前缀(1，标准 0x0C / 扩展 0x01) + 消息ID(4,LE) + 控制码(1) + 长度(2,LE) + 长度(2,LE，两处相同) + 请求类型(2,LE)。长度 = 数据域长度 + 2
- **响应帧**（16 字节头 + 数据域）：帧头(4，大端 0xB1CB7400 用于流中定位) + 控制码(1，0x1C 成功/0x0C 错误) + 消息ID(4,LE) + 未知(1) + 响应类型(2,LE) + 压缩长度(2,LE) + 未压缩长度(2,LE)
- 压缩长度 != 未压缩长度时数据域为 zlib；Go `Uint32()`/`Uint16()` 是**小端**读取（b1 cb 74 00 → 0x0074CBB1），帧头匹配才用大端
- 响应解压必须限长读取（声明长度+1），防止声明 1 字节实际解压 8MB 的内存攻击（Go TestDecodeLimitsInflatedResponse）
- 变长整数：首字节 6 位数值 + 0x40 符号位 + 0x80 继续位，后续每字节 7 位数值，最多 5 字节（第 5 字节值位 ≤ 0x0F）
- 文本字段 GBK 编码，解码后移除 NUL；C# 用 System.Text.Encoding.CodePages
- 服务器：7709 标准行情，7727 扩展行情；单次 K 线上限约 800 根

## 踩坑记录

- （暂无）

## API 部署关键事实

- TdxSharp.Api（net10 Minimal API）已部署 192.168.0.22:8090（Debian 13，**2026-11-23 重装后部署于 /srv/tdxsharp-api**，systemd Type=simple，自包含发布无需运行时；需 apt 装 libicu76，apt 源已换阿里云）
- 端点按 TSP 契约命名（symbol 格式 600000.SH，响应 {"ok":true,"data":[...]}），TSP 用 deploy/tsp-datasource.yaml 自定义数据源接入
- 部署工具链：Windows 无 sshpass → python paramiko（pip install paramiko）+ sftp 上传 tar.gz
- systemd Type=notify 对 ASP.NET Core 会超时告警，用 Type=simple
- 坑：Windows 原生 python 读不到 Git Bash 的 /tmp 路径，要用 cygpath -w 转换；dotnet build 前先杀运行中的 exe（文件锁）

## TSP 部署事实

- tick-stock-panel：容器名 TickFlow_Stock_Panel，源码 /srv/tick-stock-panel（2026-11-23 重装后重建），compose up --no-build 用预构建镜像 tick-stock-panel-app:latest（1.92GB），端口 3018，首次登录密码 tdx123456（.env AUTH_PASSWORD）
- 服务器 GitHub 不通（源码需打包上传），Docker Hub 通；PyPI 下载极慢（~100KB/s），阿里云源更快，build 用的 --build-arg PYPI_INDEX=https://mirrors.aliyun.com/pypi/simple
- **2026-11-24 重装后重建**：源码在 /srv/tick-stock-panel；registry-mirrors 机制 build 拉镜像会卡死（blob 0B 上千秒），正确做法是 docker pull docker.m.daocloud.io/library/<img> 后 tag 回原名再 build；PyPI/NPM 走 Dockerfile 默认国内镜像即可
- 容器内访问宿主 TdxSharp API：http://192.168.0.22:8090 直连可用（healthz 验证通过）
- 服务器上还有其他 Docker 服务（workbuddy2api、neko-qq×2、minecraft 已停），注意端口冲突

## TSP 自定义数据源对接事实

- TSP 自定义源目录：容器内 /app/data/data_sources/*.yaml（宿主 /srv/tick-stock-panel/data/data_sources/，本次文件名 tdxsharp.yaml），启动时 load_all，name 必须 ^[a-z0-9_]+$
- field_map 方向是 {源字段: 契约字段}（rename src→dst），validate 要求 values 覆盖各数据集 _REQUIRED 字段
- **realtime 数据集按 TSP 契约无参数调用**（必须返回全市场快照）→ TdxSharp.Api 加 /api/realtime_all（5584 只，34 秒，60s 缓存）
- 时间参数为 ISO 8601 字符串（datetime_payload）；symbols 以逗号 join 传 symbols_param；batch 控制每批 symbol 数
- 北交所代码表不走 0x0450 协议（服务器对 BJ 代码表请求无响应→超时），走 zhb.zip 的 tdxbjmore.cfg
- 踩坑：⑫ GetCodeAllAsync 分页退出条件写错（resp.Count 是本页条数非总数，Go 是 r.Count<size 即退出）导致死循环；⑬ 连续快速分页请求会被通达信服务器踢线（页间 250ms + SendAsync 重试 2 次解决）

## API 性能优化记录

- **多服务器负载均衡**：连接池默认 **12 条**（TDX_POOL_SIZE 环境变量可调 1~40），各 slot 按 stride=41/12 等距步长选起始服务器分散到 12 台（沪/京/广交替，2026-11-24 实测 distinct=12）；TdxConnection.ConnectAsync 记忆 _startOffset（本次成功地址下次排后），重连按完整候选列表遍历不再钉死单一地址；/api/debug/pool 可查各连接服务器
- 单台服务器压力 ÷4，踢线概率大幅下降；TSP rpm 限频 + SendAsync 重试兜底仍在

- TdxSharp.Api 连接池：4 条并行 StConn 轮询 + 每连接独立信号量；批量 daily/realtime 请求 4 路并行
- 效果：单只一年日线 459ms → 78ms（服务器实测 20 只批量 1.56s）；全市场 5584 只一年日K ~55 分钟 → ~8 分钟
- TSP YAML 调参：daily batch=20/rpm=300/timeout=90，adj_factor batch=20，minute batch=5/rpm=120
- "获取数据超时"根因链：① 北交所 0x0450 无响应（已修）② 代码表分页死循环（已修）③ 服务器出网 RTT 高（单连接串行 459ms/只，连接池解决）④ 全市场一年日K本身是 45 分钟量级的大任务（TSP 后台 job 跑，非真超时）

## 历史分笔偏移 bug（已修）

- Go historyTrade.Decode：num=Uint16(bs[:2])，数据区=bs[6:]（num 后跳 4 字节未知）——数据区**不含 num 前缀**
- C# 曾双重偏移：HistoryTradeMessage.Decode 切 bs[6..] 后 DecodeHistory 又切 bs[2..] → 总偏移 8 字节 → 时间读到错位字节（如 0x1380=4992）
- 现签名：DecodeHistory(byte[] data, ushort count, TradeCache c)，num 由 HistoryTradeMessage.Decode 读取传入
- 非交易日历史分笔返回畸形/空数据 → API /api/minute 捕获 InvalidDataException 返回空列表（不报 502）
- 诊断技巧：临时 debug 端点切直通解码（Decode=()=>raw）dump 原始响应头 hex，对 num/头布局逐字节核对

## realtime 行情时间戳（2026-11-24）

- /api/realtime(_all) 输出加 timestamp（拉取时刻 Unix 毫秒，北京墙钟）→ TSP YAML field_map timestamp: quote_ts → 自选列表"更新时间"与 freshness 判定（缺此字段显示"时间未确认"）
- 通达信报价帧 ServerTime 是未解析保留字段（Reserved0.ToString()，格式不可靠），不可当时间用

## API 端点全集（23 个，实盘验证）

- 标准行情：realtime / depth5 / daily / minute(分笔合成OHLC) / history_minute(分时图) / realtime_all / instruments / healthz
- 复权：adj_factor(纯乘法) / kline_qfq / kline_hfq（仿射复权 ApplyQfq/ApplyHfq，对齐通达信到分）
- 其他：call_auction / financial / company(F10目录) / company_content / blocks(板块+index回填) / zhb?part= 8种配置
- 扩展行情：ex/markets / ex/instruments / ex/quote / ex/bars / ex/minute / ex/trade —— **实验性**：ExCount 心跳可用，ex/quote 对过期合约/大响应会超时，需继续调（市场号映射/合约有效性）
- zhb part 映射坑：友好名(如"tdxzs")≠文件名("tdxzs.cfg")，switch 必须用映射后的 actualFile
- 诊断端点：/api/debug/pool(连接池) /api/debug/codepage /api/debug/histtrade

## 财务 API（对齐 TSP 五表契约）

- /api/financial?symbols=&table=metrics|income|balance_sheet|cash_flow|shares（TSP get_financials 自动注入 table 参数）
- metrics 行字段（TSP 回测因子契约）：symbol/announce_date/bps/roe/gross_margin(null)/net_margin/revenue_yoy(null)/net_income_yoy(null)/debt_to_asset_ratio/eps + 原始快照
- 协议边界：通达信 GetFinanceInfo 只有**最新一期快照**（39 字段），无历史报告期序列→同比字段 null、无营业成本→gross_margin null、三大报表只有汇总科目
- 日期换算坑：ymd 整数月份= /100%100（不是 %10000），曾错成 "2026-2610-1031"
- FormatFinancialRow(syn, FinanceInfo, table) 集中映射；shares 表含股本明细+ipo_date

## 进度日志

- 2026-11-21：初始化记忆文件；完成 V2 分支结构分析（根包统一 Client + protocol + extend 三层）。
- 2026-11-21：阶段1核心完成并全部通过测试（18/18）。踩坑：① 响应帧头 0xB1CB7400 只是大端匹配常量，字段解析全部小端；② ReadExactlyAsync 参数顺序写反导致编译错（已修）；③ GBK 需要 System.Text.Encoding.CodePages 包并注册 CodePagesEncodingProvider。
- 2026-11-21：阶段1收尾 + 阶段2第一批（57/57 通过）。踩坑：④ C# 枚举 `None=0` 与 wire 市场号 `SZ=0` 冲突，`e == Exchange.None` 会同时跳过 SZ——已将 None 改为 -1；⑤ CS0542 成员名不能与封闭类型同名（Code 类的 Code 属性改 Symbol）；⑥ Go 号段规则 `000` 开头先命中深市股票（AddPrefix("000300")=sz000300），测试期望必须忠实于 Go 而非现实语义；⑦ xunit Theory 失败消息显示 InlineData 参数值时枚举重复值会渲染错名，勿被误导。
- 2026-11-21：阶段3完成，核心库转换收尾（132/132）。踩坑：⑧ BinaryWriter.Write(char[]) 每个 char 写 2 字节，写协议 ASCII 字段必须用 Encoding.ASCII.GetBytes；⑨ 测试连了真实服务器（DialDefaultAsync 用真实 Hosts）导致断言失败——mock 测试必须 DialHostsAsync 指定本地地址；⑩ Exchange.MarketGFE=261 超出 byte，引用处需 unchecked 转换；⑪ ExConn 真实验证：7727 服务器返回品种总数 110895。
- 2026-11-21：核心库转换完成。剩余按需后补项：连接池、请求重试、volume.go 完整 InstrumentRules 换算、gbbq 本地缓存、extend 扩展层（pull/export/storage/httpserver）。
