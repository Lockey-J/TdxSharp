using System.ComponentModel.DataAnnotations;
    using System.ComponentModel.DataAnnotations.Schema;
namespace TdxSharp.Api.Modules.F10Finance.Storage;
/// <summary>CwLyb 宽表（主键 symbol+report_date，来源 TQLEX lyb）</summary>
public class CwLyb
{
    [Column("symbol")]
    [MaxLength(12)]
    public string Symbol { get; set; } = "";

    [Column("report_date")]
    public DateOnly ReportDate { get; set; }

    /// <summary>一、营业总收入 [T008]</summary>
    public double? Yyyzsr { get; set; }

    /// <summary>其中：营业成本 [T009]</summary>
    public double? Qzyycb { get; set; }

    /// <summary>营业税金及附加 [T010]</summary>
    public double? Yysjjfj { get; set; }

    /// <summary>销售费用 [T011]</summary>
    public double? Xsfy { get; set; }

    /// <summary>管理费用 [T012]</summary>
    public double? Glfy { get; set; }

    /// <summary>财务费用 [T014]</summary>
    public double? Cwfy { get; set; }

    /// <summary>资产减值损失 [T015]</summary>
    public double? Zcjzss { get; set; }

    /// <summary>公允价值变动收益 [T016]</summary>
    public double? Gyjzbdsy { get; set; }

    /// <summary>投资收益 [T017]</summary>
    public double? Tzsy { get; set; }

    /// <summary>其中：对联营企业和合营企业的投资收益 [T018]</summary>
    public double? Qzdlyqyhhyqydtzsy { get; set; }

    /// <summary>三、营业利润 [T020]</summary>
    public double? Syylr { get; set; }

    /// <summary>加：营业外收入 [T022]</summary>
    public double? Jyywsr { get; set; }

    /// <summary>减：营业外支出 [T023]</summary>
    public double? Jyywzc { get; set; }

    /// <summary>四、利润总额 [T026]</summary>
    public double? Slrze { get; set; }

    /// <summary>减：所得税 [T027]</summary>
    public double? Jsds { get; set; }

    /// <summary>五、净利润 [T029]</summary>
    public double? Wjlr { get; set; }

    /// <summary>归属于母公司股东的净利润 [T030]</summary>
    public double? Gsymgsgddjlr { get; set; }

    /// <summary>少数股东损益 [T031]</summary>
    public double? Ssgdsy { get; set; }

    /// <summary>其中：营业收入 [T035]</summary>
    public double? Qzyyysr { get; set; }

    /// <summary>六、其他综合收益 [T038]</summary>
    public double? Qtqysy { get; set; }

    /// <summary>七、综合收益总额 [T039]</summary>
    public double? Qzhsyze { get; set; }

    /// <summary>归属于母公司股东的综合收益总额 [T040]</summary>
    public double? Gsymgsgddzhsyze { get; set; }

    /// <summary>归属于少数股东的综合收益总额 [T041]</summary>
    public double? Gsyssgddzhsyze { get; set; }

    /// <summary>其他收益 [T057]</summary>
    public double? Qtsy { get; set; }

    /// <summary>资产处置收益 [T058]</summary>
    public double? Zcczsy { get; set; }

    /// <summary>持续经营净利润 [T059]</summary>
    public double? Cxjyjlr { get; set; }

    /// <summary>研发费用 [T061]</summary>
    public double? Yffy { get; set; }

    /// <summary>信用减值损失 [T062]</summary>
    public double? Xyjzss { get; set; }

    /// <summary>二、营业总成本 [T064]</summary>
    public double? Eyyzcb { get; set; }

    /// <summary>其中：利息费用 [T065]</summary>
    public double? Qzlxfy { get; set; }

    /// <summary>利息收入 [T066]</summary>
    public double? Lxsr { get; set; }

    /// <summary>信用减值损失(新) [T067]</summary>
    public double? Xyjzssx { get; set; }

    /// <summary>资产减值损失(新) [T068]</summary>
    public double? Zcjzssx { get; set; }

    /// <summary>扣除非经常性损益后的净利润 [cT010]</summary>
    public double? Kcfjcxsyhdjlr { get; set; }

    /// <summary>单季一、营业总收入 [T008_dj]</summary>
    public double? YyyzsrDj { get; set; }

    /// <summary>单季其中：营业成本 [T009_dj]</summary>
    public double? QzyycbDj { get; set; }

    /// <summary>单季营业税金及附加 [T010_dj]</summary>
    public double? YysjjfjDj { get; set; }

    /// <summary>单季销售费用 [T011_dj]</summary>
    public double? XsfyDj { get; set; }

    /// <summary>单季管理费用 [T012_dj]</summary>
    public double? GlfyDj { get; set; }

    /// <summary>单季财务费用 [T014_dj]</summary>
    public double? CwfyDj { get; set; }

    /// <summary>单季资产减值损失 [T015_dj]</summary>
    public double? ZcjzssDj { get; set; }

    /// <summary>单季公允价值变动收益 [T016_dj]</summary>
    public double? GyjzbdsyDj { get; set; }

    /// <summary>单季投资收益 [T017_dj]</summary>
    public double? TzsyDj { get; set; }

    /// <summary>单季其中：对联营企业和合营企业的投资收益 [T018_dj]</summary>
    public double? QzdlyqyhhyqydtzsyDj { get; set; }

    /// <summary>单季三、营业利润 [T020_dj]</summary>
    public double? SyylrDj { get; set; }

    /// <summary>单季加：营业外收入 [T022_dj]</summary>
    public double? JyywsrDj { get; set; }

    /// <summary>单季减：营业外支出 [T023_dj]</summary>
    public double? JyywzcDj { get; set; }

    /// <summary>单季四、利润总额 [T026_dj]</summary>
    public double? SlrzeDj { get; set; }

    /// <summary>单季减：所得税 [T027_dj]</summary>
    public double? JsdsDj { get; set; }

    /// <summary>单季五、净利润 [T029_dj]</summary>
    public double? WjlrDj { get; set; }

    /// <summary>单季归属于母公司股东的净利润 [T030_dj]</summary>
    public double? GsymgsgddjlrDj { get; set; }

    /// <summary>单季少数股东损益 [T031_dj]</summary>
    public double? SsgdsyDj { get; set; }

    /// <summary>单季其中：营业收入 [T035_dj]</summary>
    public double? QzyyysrDj { get; set; }

    /// <summary>单季六、其他综合收益 [T038_dj]</summary>
    public double? QtqysyDj { get; set; }

    /// <summary>单季七、综合收益总额 [T039_dj]</summary>
    public double? QzhsyzeDj { get; set; }

    /// <summary>单季归属于母公司股东的综合收益总额 [T040_dj]</summary>
    public double? GsymgsgddzhsyzeDj { get; set; }

    /// <summary>单季归属于少数股东的综合收益总额 [T041_dj]</summary>
    public double? GsyssgddzhsyzeDj { get; set; }

    /// <summary>单季其他收益 [T057_dj]</summary>
    public double? QtsyDj { get; set; }

    /// <summary>单季资产处置收益 [T058_dj]</summary>
    public double? ZcczsyDj { get; set; }

    /// <summary>单季持续经营净利润 [T059_dj]</summary>
    public double? CxjyjlrDj { get; set; }

    /// <summary>单季研发费用 [T061_dj]</summary>
    public double? YffyDj { get; set; }

    /// <summary>单季信用减值损失 [T062_dj]</summary>
    public double? XyjzssDj { get; set; }

    /// <summary>单季二、营业总成本 [T064_dj]</summary>
    public double? EyyzcbDj { get; set; }

    /// <summary>单季其中：利息费用 [T065_dj]</summary>
    public double? QzlxfyDj { get; set; }

    /// <summary>单季利息收入 [T066_dj]</summary>
    public double? LxsrDj { get; set; }

    /// <summary>单季信用减值损失(新) [T067_dj]</summary>
    public double? XyjzssxDj { get; set; }

    /// <summary>单季资产减值损失(新) [T068_dj]</summary>
    public double? ZcjzssxDj { get; set; }

    /// <summary>单季扣除非经常性损益后的净利润 [cT010_dj]</summary>
    public double? KcfjcxsyhdjlrDj { get; set; }
}
