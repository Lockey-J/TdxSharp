# F10 财务数据采集模块（F10Finance）— 接手文档

> 定稿 v10（2026-11-27，**采集链路已全部实现并冒烟验证通过**：601666 解析 84×4 表、lyb/xjllb 单季差分 vs 官方 xlsx 31/29 值 0 不一致、zyzb 单季 13 值 0 不一致）。本文档面向后续接手的 agent / 开发者，覆盖：数据来源 API、字段映射、口径规则、MariaDB 建库设计、tdxsharp 独立模块集成方案、调度说明。
> 字段中文定稿：`F:\CSharp\AI\github\cw_f10_fields.md`（v9）；编码→拼音字段名机器可读映射：`f10_field_names_all.json`；审计明细：`f10_mapping_v6.json`、`f10_enhance_confirm2.json`、`f10_final_map.json`(meta)。

## 1. 模块目标与范围

- 从通达信 F10 财务分析 HTTP 接口（TQLEX）采集全市场 5 张报表数据，落 MariaDB（宿主 192.168.0.22:3307，容器 tdx-mariadb）。
- 作为 **tdxsharp 项目内独立模块**，不与 MarketDataService 等现有模块混合。
- 数据用途：TSP 面板财务数据集（yaml financial 数据集）、换手率流通股本补全的最终数据源。

## 2. 数据来源 API（TQLEX）

### 2.1 请求方式

```
POST http://static.tdx.com.cn:7615/TQLEX?Entry=CWServ.tdxf10_gg_cwfx
Content-Type: application/json
Body: {"Params": ["<symbol>", "<table>", ""]}
```

- `symbol`：**6 位裸代码，严禁带 `.SH`/`.SZ` 后缀**——带后缀返回 `ErrorCode: -1005`（已踩坑）。
- `table`：`zyzb` / `zcfzb` / `lyb` / `xjllb` / `gbjg`（股本结构用 `Entry=CWServ.tdxf10_gg_gbjg`）。
- 第三参数恒传空串 `""`：已实测 `0/1/2/3/dj/nd/tj/d/y` 及表名变体（zcfzb_dj 等）均无口径差异，三张报表**接口只提供报告期数据**，不要浪费时间探测其他口径。
- 无鉴权、无限流已知问题；单请求返回全历史（84 期 × 全列），全市场 5584 只 × 5 表 = ~2.8 万次请求即可采完。

### 2.2 各数据集返回结构

| table | ResultSet | 内容 | 日期列 | 期数 | 入库 |
|----|----|----|----|----|----|
| zyzb | RS[0] | 主要指标**按单季度**（含环比列 yyzsrhb/jlrhb/kfjlrhb） | T002 | 79（2007Q1 起） | **入库，字段加 `_dj`** |
| zyzb | RS[1] | 主要指标**按报告期**（mgsy/tbmgsy/mgjzc/... 拼音列 + N003/N004/N009/N011/N012 镜像列） | rq | 84 | 入库（镜像列跳过） |
| zyzb | RS[2] | 扣非净利润 kfjlr（按报告期） | rq | 84 | 入库 |
| zyzb | RS[3] | 同比计算基准对（T006: 071001 本期 / 071002 上年同期） | — | 161 行 | **不入库** |
| zyzb | RS[4] | 元信息（股票名） | — | 1 行 | 不入库 |
| zcfzb/lyb/xjllb | RS[0] | 报告期全列（71/35/69 列 × 84 期） | 首列 | 84 | 入库 |
| zcfzb/lyb/xjllb | RS[末] | 元信息 rtype/nhytype/zqname | — | 1 行 | 不入库 |
| gbjg | RS[0] | 股本结构（T003 总股本/T010 流通A股/T011 无限售/N010 自由流通/T004 实际流通A股） | T002 | 84 | 入库 |

⚠️ 历史教训：wdzb（"我的指标"）曾误当主要指标，已弃用；其 N 编码语义与 zyzb 的 N 编码**不同**（wdzb N012=每股经营现金流，zyzb N012=归母净利镜像列），不可混用（存档 `f10_html_names.json`）。

### 2.3 解析坑点

1. **ColName 重复编码**：zcfzb 出现两个 T120（旧准则列 + 新准则列），lyb 亦有两处——解析时按**位置**给第二个起加 `_2` 后缀（`T120_2`），直接按列名字典会互相覆盖（已踩坑）。
2. **数值是字符串**：Content 全为文本，`double.TryParse` 转 DOUBLE。
3. **日期列名不统一**：zyzb RS1 用 `rq`，RS0/其他表首列名各异（T002/T002 等），解析时按"首个日期格式列"定位而不是按列名。
4. **sjyj（审计意见）是文本**：zyzb 表内唯一非数值字段，宽表用 VARCHAR 或不落库。

## 3. 口径规则与字段命名（定稿 v9）

### 3.1 归属期后缀

| 归属期 | 后缀 | 来源 |
|----|----|----|
| 按报告期 | 无后缀（默认） | 接口原始数据 |
| 按单季度 | `_dj` | zyzb=RS[0] 直接取；lyb/xjllb=**累计差分**（单季=本期累计−上季累计，Q1 单季=Q1 累计）；zcfzb 无单季度（时点数） |
| 按年度 | `_nd` | 报告期 12-31 期筛选（数值与报告期完全相同） |
| 按同季度 | `_tj` | 报告期 09-30 期筛选（同上） |

- 推导规则已用官方 601666 四口径导出表全量验证 **0 失败**（lyb 32 列、xjllb 36 列差分全等）。
- `_nd`/`_tj` 与报告期子集同值，可落库亦可查询端 `report_date LIKE '%-12-31'` 过滤；`_dj` 是真正的新数据必须落库。
- 非报告期字段 field_code 同步加后缀（`T029_dj`），field_name 加后缀（`lyb_wjlrsy_dj`）。

### 3.2 字段清单

全部 210 个编码的中文定稿见 `cw_f10_fields.md`（v9），要点：

- zyzb 20 个（mgsy 每股基本收益、tbmgsy 摊薄每股收益、mgjzc 每股净资产、lrze 利润总额、jyr 归母净利润、jzzsyl 摊薄ROE、xsmll 毛利率、jlrtbzzl 净利润同比、yysrtb 收入同比、pjjzcsyl 平均ROE、kfjlr 扣非净利润 等）——已与官方导出 xlsx 84 期逐值零差异校验。
- zcfzb 70、lyb 34、xjllb 68、gbjg 5：全部有中文名。确认方式四档：✓ 多表确认 / ✓ 用户裁定 / ✓ 网页配置 / ✗（仅剩 xjllb T072 待定）。
- 关键裁定记录：zcfzb T039=资产总计 / T072=负债和股东权益合计（会计恒等两行全同，用户裁定）；lyb T008=一、营业总收入 / T035=其中：营业收入（单一业务分部两行全同，用户裁定）；xjllb T063=归属于少数股东的综合收益总额 / T067=信用减值损失（用户裁定，全空列）；重复 ColName T120=旧准则应收票据及应收账款（仅 2017-2019 三期）。
- 跨表字典注意：T 编码**跨表同码不同义**（zcfzb T063=实收资本、lyb T063=少数股东综合收益总额），永远按 `table_type + field_code` 联合定位。

## 4. MariaDB 建库设计（面向大数据量 + C# EF 批量查询）

### 4.1 选型：宽表（每 table_type 一张表），不用 EAV

理由：全市场数据量 = 5584 股 × 84 期 ≈ **47 万行/表**（5 表合计 ~220 万行），行数小、列固定（通达信编码体系稳定）；EF 直接 DbSet 强类型映射，整期查询=单行命中、单指标跨期=主键前缀扫描，无需聚合。EAV（5500 万行）查询整期要 GROUP_CONCAT 200 行，EF 侧别扭且慢。

### 4.2 DDL（`deploy/f10_cw_schema.sql`）

```sql
CREATE DATABASE IF NOT EXISTS cw_f10 DEFAULT CHARSET utf8mb4 COLLATE utf8mb4_general_ci;
USE cw_f10;

-- 每表主键 (symbol, report_date)：整期查询=单行；单指标跨期=主键前缀扫描
-- 列名 = field_name（拼音，定稿 v9）；单季度列加 _dj 后缀与报告期列并存
-- 年度/同季度不建列（与报告期 12-31 / 09-30 期同值，查询端过滤）

CREATE TABLE cw_zyzb (
  symbol      VARCHAR(12)  NOT NULL,
  report_date DATE         NOT NULL,
  mgsy        DOUBLE NULL, tbmgsy DOUBLE NULL, mgjzc DOUBLE NULL, mgxjll DOUBLE NULL,
  mgwfplr     DOUBLE NULL, gjj    DOUBLE NULL, lrze   DOUBLE NULL, jyr    DOUBLE NULL,
  jzzsyl      DOUBLE NULL, xsmll  DOUBLE NULL, jlrtbzzl DOUBLE NULL, yysrtb DOUBLE NULL,
  pjjzcsyl    DOUBLE NULL, kfjlr  DOUBLE NULL,
  mgsy_dj     DOUBLE NULL, tbmgsy_dj DOUBLE NULL, mgjzc_dj DOUBLE NULL, mgxjll_dj DOUBLE NULL,
  mgwfplr_dj  DOUBLE NULL, gjj_dj DOUBLE NULL, lrze_dj DOUBLE NULL, jyr_dj DOUBLE NULL,
  jzzsyl_dj   DOUBLE NULL, xsmll_dj DOUBLE NULL, kfjlr_dj DOUBLE NULL,
  yyszsr_dj   DOUBLE NULL, jlr_dj DOUBLE NULL, kfjlrhb_dj DOUBLE NULL,  -- RS0 环比列（单季度口径）
  sjyj        VARCHAR(64) NULL,
  PRIMARY KEY (symbol, report_date),
  KEY idx_rd (report_date)          -- 全市场横截面（某期全部股票）
) ENGINE=InnoDB;

CREATE TABLE cw_zcfzb ( /* 70 列：zcfzb_zczj, zcfzb_fzhj, ... 详见 f10_field_names_all.json */
  symbol VARCHAR(12) NOT NULL, report_date DATE NOT NULL,
  PRIMARY KEY (symbol, report_date), KEY idx_rd (report_date)) ENGINE=InnoDB;

CREATE TABLE cw_lyb ( /* 34 + _dj 34 列 */ ... ) ENGINE=InnoDB;
CREATE TABLE cw_xjllb ( /* 69 + _dj 列 */ ... ) ENGINE=InnoDB;
CREATE TABLE cw_gbjg ( /* 5 列 */ ... ) ENGINE=InnoDB;

-- 字段维表（可选，供前端/文档联查中文名）
CREATE TABLE cw_field_dict (
  table_type VARCHAR(16) NOT NULL, field_code VARCHAR(16) NOT NULL,
  field_name VARCHAR(48) NOT NULL, cn_name VARCHAR(96) NOT NULL,
  period VARCHAR(8) NOT NULL DEFAULT 'bg',   -- bg=报告期 dj=单季度 nd=年度 tj=同季度
  confirmed VARCHAR(24) NOT NULL,            -- xlsx多表/用户裁定/网页配置/待定
  PRIMARY KEY (table_type, field_code)) ENGINE=InnoDB;
```

完整列定义脚本由 `f10_field_names_all.json` 生成（tools 脚本，见 §6）。

### 4.3 EF Core 配置

```csharp
// Pomelo.EntityFrameworkCore.MySql (net10.0 兼容 9.x)
public class F10DbContext : DbContext
{
    public DbSet<CwZyzb> ZyZb => Set<CwZyzb>();
    public DbSet<CwZcfzb> ZcFzb => Set<CwZcfzb>();
    // ...
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<CwZyzb>(e => {
            e.HasKey(x => new { x.Symbol, x.ReportDate });   // 复合主键
            e.Property(x => x.Symbol).HasMaxLength(12);
            // DOUBLE 列逐个 HasColumnType("double")——由生成器代码统一产出
        });
    }
}
```

- **批量查询**：整期 `WHERE Symbol==s && ReportDate==d`（主键单行）；跨期 `WHERE Symbol==s ORDER BY ReportDate`（主键前缀）；横截面 `WHERE ReportDate==d`（idx_rd）。
- **批量写入**：采集 5584 股一次性 `AddRange` + `SaveChanges`（Pomelo 自动分批）；首次全量灌库用 `MySqlBulkLoader`（LOAD DATA LOCAL INFILE）快一个量级。
- **更新语义**：报告期数据可能重发（更正公告），采集统一 `INSERT ... ON DUPLICATE KEY UPDATE`（EF 层用 raw SQL 执行 upsert，或先删后插当前 symbol+期）。

## 5. tdxsharp 独立模块设计（F10Finance）

### 5.1 目录结构（严格独立，不与 MarketDataService 混合）

```
src/TdxSharp.Api/Modules/F10Finance/
├── F10FinanceModule.cs        // ✅ 模块入口: AddF10Finance()（DI/DbContext/HttpClient/HostedService 注册）
├── F10Endpoints.cs            // ✅ /api/f10/* 端点（tqlex/collect/collect-all/scan/progress/查询/debug-parse）
├── F10Options.cs              // ✅ F10Options 配置 + F10CollectorState 运行状态
├── F10CollectorService.cs     // ✅ BackgroundService: 每日 21:00 定时增量扫描 + 手动触发 + CollectOneAsync
├── Composition 之外的桥接     // src/TdxSharp.Api/Composition/F10SymbolProviderBridge.cs（IF10SymbolProvider 实现，
│                              //   反射读 MarketDataService 匿名对象；F10 模块自身不依赖行情模块）
├── Tqlex/
│   ├── TqlexClient.cs         // ✅ TQLEX HTTP 客户端（Post、去后缀校验、重试 3 次、gbjg 两参数）
│   └── TqlexResponse.cs       // ✅ ResultSets/ColName/Content(JsonElement) 原始模型
├── Parse/
│   ├── F10FieldMap.cs         // ✅ f10_gen_fieldmap.py 生成：ColName→实体赋值委托（T120_2 按位置分流）
│   ├── ResultSetParser.cs     // ✅ 日期列定位、列名去重 _2、number/string 双兼容、zyzb 三路 RS 合并
│   └── PeriodDeriver.cs       // ✅ lyb/xjllb 单季累计差分（Q1=Q1累计，上季缺失置空）
└── Storage/
    ├── F10DbContext.cs        // ✅ 已生成（Pomelo.EntityFrameworkCore.MySql 9.0.0 已加入 csproj）
    ├── Entities/              // ✅ 已生成: CwZyzb(28列)/CwZcfzb(70)/CwLyb(68)/CwXjllb(134)/CwGbjg(5)
    └── F10BulkWriter.cs       // ✅ 先删后插（按 symbol，幂等、容重发更正）+ ChangeTracker.Clear 控内存
```

**已就绪产物**（生成器 `F:/CSharp/AI/github/f10_gen_schema.py` / `f10_gen_entities.py` / `f10_gen_fieldmap.py`，与定稿 JSON 严格同源，改动字段必须重新生成三个文件）：
- `deploy/f10_cw_schema.sql`：完整建库 DDL（5 宽表 305 列 + cw_field_dict 维表含中文名/确认方式），可直接在 MariaDB 执行。
- `Storage/Entities/*.cs` + `F10DbContext.cs`：与 DDL 逐列一致（HasColumnName=定稿拼音名）。
- `Parse/F10FieldMap.cs`：运行时 ColName→实体委托映射，键=ColName（重复列按位置加 `_2`）。
- 属性名规则：field_name 去表前缀转 PascalCase（`zyzb_gjj`→`Gjj`、`zyzb_dj_jlrhb`→`DjJlrhb`、`lyb_wjlrsy_dj`→`WjlrsyDj`）。
- ⚠️ 冒烟验证（2026-11-27，本机 601666）：报告期 lyb 31 值 vs API 原始 0 不一致；单季差分 vs 官方 xlsx：lyb 31、xjllb 29 值 0 不一致；zyzb 单季 13 值 vs RS0 原始 0 不一致。xjllb T072 全空列不建列不解析（SKIP_CODE）。

### 5.2 接入点（Program.cs 已接线）

```csharp
builder.Services.AddF10Finance(builder.Configuration);   // F10FinanceModule.cs 提供
builder.Services.AddSingleton<IF10SymbolProvider, MarketDataF10SymbolProvider>();  // 组合根桥接（Composition/）
app.MapF10Endpoints();                                    // /api/f10/* 全部前缀独立
```

### 5.3 端点（已实现）

| 端点 | 方法 | 用途 |
|----|----|----|
| `GET /api/f10/tqlex?symbol=&table=` | GET | TQLEX 原始返回代理（演示页测试用，不落库） |
| `GET /api/f10/debug-parse/{symbol}` | GET | 解析链调试（不落库）：各表行数/首末期/latest 行实体 JSON |
| `POST /api/f10/collect/{symbol}` | POST | 单只采集 5 表落库（先删后插，幂等，可反复调） |
| `POST /api/f10/collect-all` | POST | 后台强制全市场重采（约 2 小时），进度看 progress |
| `POST /api/f10/scan` | POST | 手动触发一次增量扫描（与每日定时同逻辑，运行中返回 409） |
| `GET /api/f10/progress` | GET | 调度状态/计数/库内覆盖（symbols_in_db、latest_report_date） |
| `GET /api/f10/{table}/{symbol}?limit=` | GET | 单股整期查询（主键前缀，报告期降序） |
| `GET /api/f10/{table}?date=` | GET | 全市场横截面（idx_rd 二级索引） |

### 5.4 配置（appsettings.json 已加节）

```json
"F10Finance": {
  "Enabled": true,
  "TqlexBaseUrl": "http://static.tdx.com.cn:7615",
  "ConnStr": "Server=192.168.0.22;Port=3307;Database=cw_f10;User=f10;Password=CHANGE_ME;CharSet=utf8mb4",
  "Parallelism": 4,
  "DailyScanTime": "21:00",
  "CatchUpWindowHours": 12
}
```

⚠️ 部署前必须改服务器上的 `ConnStr`（当前 CHANGE_ME 占位）。ConnStr 为空时采集端点显式报错、定时器空转，仅 tqlex/debug-parse 可用。

### 5.5 采集调度（已实现：每日 21:00 增量）

- **每日 21:00**（`DailyScanTime` 可改）：增量扫描全市场。增量判据 = 库内 `cw_zyzb` 该股 `MAX(report_date)` < TQLEX 最新披露期；先只拉 zyzb 探测（1 请求），有新期才补采 5 表（先删后插该股，容更正公告回灌）。5584 只探测 ≈ 并发 4 下约 25-40 分钟；有新披露的股票才多花 4 请求。
- **启动补跑**：进程启动时若处于扫描时刻后的补跑窗口内（`CatchUpWindowHours`，默认 12h 跨夜），10 秒后补跑一次（增量幂等，重跑安全）；窗口外启动不补跑，等下一个日程。
- **失败重试（2026-12-03 加固）**：定时/补跑扫描异常中止后 **10 分钟后重试，最多 8 次**（覆盖 TQLEX 抖动窗口），不再"失败一次等 24h"。历史事故：12-02 21:00 一批请求撞上 30s 超时，`TaskCanceledException` 被当成停机取消穿透到外层，整轮扫描 30 秒即中止，当日披露全丢。
- **故障隔离**：单只股票失败只计入 `failed`（不再中断整轮）；连续 30 只失败判定 TQLEX/网络整体故障，提前中止本轮并转入重试。TQLEX 客户端对传输层故障（超时/连接重置/截断 JSON）自动重试 4 次，业务错误（`ErrorCode != 0`）不重试。
- **股票清单来源**：`IF10SymbolProvider` 接口——组合根注入 `MarketDataF10SymbolProvider`（全市场代码表，60 分钟缓存）；未注入时用默认 `DbF10SymbolProvider`（查 cw_zyzb distinct symbol，首采需先手动 collect-all）。
- 首次全量：`POST /api/f10/collect-all`（2.8 万请求，并发 4，约 2 小时，后台运行）。
- 演示页（首页 `/`）已加 6 张 F10 测试卡片：TQLEX 原始探测 / 单股采集落库 / 手动增量扫描 / 全市场重采 / 采集进度 / 查询（单股+横截面）。

### 5.6 资源隔离（与行情链路零争用，重要）

F10 采集与 MarketDataService 的行情链路**完全隔离**，后续排查性能问题时不要混淆：

| 维度 | F10 采集 | 行情链路（分钟K/realtime_all） |
|----|----|----|
| 通道 | HTTP → static.tdx.com.cn:7615（TQLEX） | TDX TCP 连接池（160 连接 / 4 台） |
| 资源 | 独立 HttpClientFactory 客户端 | 池化 TCP 连接 + HistTickGate 节流 |
| 时段 | 21:00 定时 + 手动 | 后台实时拉取仅 9:00-16:00（TryStartBackgroundRealtimePull 守卫）；修复轮 3s 轮询 |
| 缓存 | 无（先删后插幂等） | 分钟K当日 2.5s TTL/历史 24h（3000 条上限）；realtime_all 60s 缓存 |

- 分钟K盘中变慢的既有结论（2026-11-26）：缓存命中 0.05s（6 倍提速已部署）；慢路径 = 窗口模式不缓存 + 冷标的 0.3-0.77s（TDX RTT 固有）+ 历史补齐被 HistTickGate 串行（1 并发 + 150ms）+ 后台实时拉取与修复轮抢池产生空帧重试。
- F10 采集不占 TDX 连接池、21:00 也不在后台拉取时段内——**对盘中分钟K性能零影响**。

## 6. 校验与运维要点（给接手 agent）

1. **标准答案**：`G:\财务分析\601666-*.xlsx`（15 份四口径官方导出）+ 桌面 4 份报告期 xlsx——任何映射/解析改动先跑 601666 比对（脚本 `f10_remap_multi.py`、`f10_koujing.py` 可复用）。
2. **覆盖率检查**：采集完成后抽查 (symbol, table, report_date, field_code) 非空率；601666 的 19152 数据点基准在 `601666_organized.json`。
3. **已验证结论不要重测**：第三参数无口径意义、表名变体无数据、TQLEX 无限流——见 §2.1。
4. **不要动**：`cw_f10_fields.md` 的已裁定编码（✓ 用户裁定），除非有新的官方证据。
5. 相关文件索引：定稿文档 `F:\CSharp\AI\github\cw_f10_fields.md`；映射 JSON `f10_final_map.json` / `f10_field_names_all.json` / `f10_mapping_v6.json`；比对脚本 `f10_remap_multi.py` / `f10_koujing.py` / `f10_doc_v7.py`；F10 页面配置存档 `f10_601666.html`。
