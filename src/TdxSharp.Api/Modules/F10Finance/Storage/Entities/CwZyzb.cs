using System.ComponentModel.DataAnnotations;
    using System.ComponentModel.DataAnnotations.Schema;
namespace TdxSharp.Api.Modules.F10Finance.Storage;
/// <summary>CwZyzb 宽表（主键 symbol+report_date，来源 TQLEX zyzb）</summary>
public class CwZyzb
{
    [Column("symbol")]
    [MaxLength(12)]
    public string Symbol { get; set; } = "";

    [Column("report_date")]
    public DateOnly ReportDate { get; set; }

    /// <summary>每股公积金(元) [gjj]</summary>
    public double? Gjj { get; set; }

    /// <summary>净利润同比增长率% [jlrtbzzl]</summary>
    public double? Jlrtbzzl { get; set; }

    /// <summary>归属于母公司净利润(元) [jyr]</summary>
    public double? Jyr { get; set; }

    /// <summary>摊薄净资产收益率% [jzzsyl]</summary>
    public double? Jzzsyl { get; set; }

    /// <summary>扣非净利润(元) [kfjlr]</summary>
    public double? Kfjlr { get; set; }

    /// <summary>利润总额(元) [lrze]</summary>
    public double? Lrze { get; set; }

    /// <summary>每股净资产(元) [mgjzc]</summary>
    public double? Mgjzc { get; set; }

    /// <summary>每股基本收益(元) [mgsy]</summary>
    public double? Mgsy { get; set; }

    /// <summary>每股未分配利润(元) [mgwfplr]</summary>
    public double? Mgwfplr { get; set; }

    /// <summary>每股经营性现金流量(元) [mgxjll]</summary>
    public double? Mgxjll { get; set; }

    /// <summary>平均净资产收益率% [pjjzcsyl]</summary>
    public double? Pjjzcsyl { get; set; }

    /// <summary>审计意见 [sjyj]</summary>
    public string? Sjyj { get; set; }

    /// <summary>摊薄每股收益(元) [tbmgsy]</summary>
    public double? Tbmgsy { get; set; }

    /// <summary>销售毛利率% [xsmll]</summary>
    public double? Xsmll { get; set; }

    /// <summary>营业总收入同比增长率% [yysrtb]</summary>
    public double? Yysrtb { get; set; }

    /// <summary>单季净利润环比增长率% [jlrhb]</summary>
    public double? DjJlrhb { get; set; }

    /// <summary>单季净利润同比增长率% [jlrtbzzl]</summary>
    public double? DjJlrtbzzl { get; set; }

    /// <summary>单季归属于母公司净利润(元) [jyr]</summary>
    public double? DjJyr { get; set; }

    /// <summary>单季摊薄净资产收益率% [jzzsyl]</summary>
    public double? DjJzzsyl { get; set; }

    /// <summary>单季扣非净利润(元) [kfjlr]</summary>
    public double? DjKfjlr { get; set; }

    /// <summary>单季扣非净利润环比增长率% [kfjlrhb]</summary>
    public double? DjKfjlrhb { get; set; }

    /// <summary>单季利润总额(元) [lrze]</summary>
    public double? DjLrze { get; set; }

    /// <summary>单季每股基本收益(元) [mgsy]</summary>
    public double? DjMgsy { get; set; }

    /// <summary>单季每股经营性现金流量(元) [mgxjll]</summary>
    public double? DjMgxjll { get; set; }

    /// <summary>单季平均净资产收益率% [pjjzcsyl]</summary>
    public double? DjPjjzcsyl { get; set; }

    /// <summary>单季销售毛利率% [xsmll]</summary>
    public double? DjXsmll { get; set; }

    /// <summary>单季营业总收入同比增长率% [yysrtb]</summary>
    public double? DjYysrtb { get; set; }

    /// <summary>单季营业总收入环比增长率% [yyzsrhb]</summary>
    public double? DjYyzsrhb { get; set; }
}
