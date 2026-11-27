using System.ComponentModel.DataAnnotations;
    using System.ComponentModel.DataAnnotations.Schema;
namespace TdxSharp.Api.Modules.F10Finance.Storage;
/// <summary>CwZcfzb 宽表（主键 symbol+report_date，来源 TQLEX zcfzb）</summary>
public class CwZcfzb
{
    [Column("symbol")]
    [MaxLength(12)]
    public string Symbol { get; set; } = "";

    [Column("report_date")]
    public DateOnly ReportDate { get; set; }

    /// <summary>货币资金 [T007]</summary>
    public double? Hbzj { get; set; }

    /// <summary>以公允价值计量且其变动计入当期损益的金融资产 [T008]</summary>
    public double? Ygyjzjlqqbdjrdqsydjrzc { get; set; }

    /// <summary>其中：应收票据 [T009]</summary>
    public double? Qzyspj { get; set; }

    /// <summary>应收账款 [T010]</summary>
    public double? Yszk { get; set; }

    /// <summary>预付账款 [T011]</summary>
    public double? Yfzk { get; set; }

    /// <summary>其他应收款 [T012]</summary>
    public double? Qtysk { get; set; }

    /// <summary>存货(净额) [T016]</summary>
    public double? Chje { get; set; }

    /// <summary>一年内到期的非流动资产 [T018]</summary>
    public double? Ynndqdfldzc { get; set; }

    /// <summary>其他流动资产 [T019]</summary>
    public double? Qtldzc { get; set; }

    /// <summary>流动资产合计 [T020]</summary>
    public double? Ldzchj { get; set; }

    /// <summary>可供出售金融资产 [T021]</summary>
    public double? Kgcsjrzc { get; set; }

    /// <summary>持有至到期投资 [T022]</summary>
    public double? Czddqtz { get; set; }

    /// <summary>长期股权投资 [T024]</summary>
    public double? Cqgqtz { get; set; }

    /// <summary>投资性房地产 [T025]</summary>
    public double? Tzxfdc { get; set; }

    /// <summary>固定资产净额 [T026]</summary>
    public double? Gdzcje { get; set; }

    /// <summary>在建工程 [T027]</summary>
    public double? Zjgc { get; set; }

    /// <summary>生产性生物资产 [T030]</summary>
    public double? Scxswzc { get; set; }

    /// <summary>油气资产 [T031]</summary>
    public double? Yqzc { get; set; }

    /// <summary>无形资产 [T032]</summary>
    public double? Wxzc { get; set; }

    /// <summary>开发支出 [T033]</summary>
    public double? Kfzc { get; set; }

    /// <summary>商誉 [T034]</summary>
    public double? Sy { get; set; }

    /// <summary>长期待摊费用 [T035]</summary>
    public double? Cqdtfy { get; set; }

    /// <summary>递延所得税资产 [T036]</summary>
    public double? Dysdszc { get; set; }

    /// <summary>其他非流动资产 [T037]</summary>
    public double? Qtfldzc { get; set; }

    /// <summary>非流动资产合计 [T038]</summary>
    public double? Fldzchj { get; set; }

    /// <summary>资产总计 [T039]</summary>
    public double? Zczj { get; set; }

    /// <summary>短期借款 [T040]</summary>
    public double? Dqjk { get; set; }

    /// <summary>以公允价值计量且其变动计入当期损益的金融负债 [T041]</summary>
    public double? Ygyjzjlqqbdjrdqsydjrfz { get; set; }

    /// <summary>其中：应付票据 [T042]</summary>
    public double? Qzyfpj { get; set; }

    /// <summary>应付账款 [T043]</summary>
    public double? Yfzk2 { get; set; }

    /// <summary>预收账款 [T044]</summary>
    public double? Yszk2 { get; set; }

    /// <summary>应付职工薪酬 [T045]</summary>
    public double? Yfzgxc { get; set; }

    /// <summary>应交税费 [T046]</summary>
    public double? Yjsf { get; set; }

    /// <summary>其他应付款 [T049]</summary>
    public double? Qtyfk { get; set; }

    /// <summary>一年内到期的非流动负债 [T051]</summary>
    public double? Ynndqdfldfz { get; set; }

    /// <summary>其他流动负债 [T052]</summary>
    public double? Qtldfz { get; set; }

    /// <summary>流动负债合计 [T053]</summary>
    public double? Ldfzhj { get; set; }

    /// <summary>长期借款 [T054]</summary>
    public double? Cqjk { get; set; }

    /// <summary>应付债券 [T055]</summary>
    public double? Yfzq { get; set; }

    /// <summary>长期应付款 [T056]</summary>
    public double? Cqyfk { get; set; }

    /// <summary>专项应付款 [T057]</summary>
    public double? Zxyfk { get; set; }

    /// <summary>预计负债 [T058]</summary>
    public double? Yjfz { get; set; }

    /// <summary>递延所得税负债 [T059]</summary>
    public double? Dysdsfz { get; set; }

    /// <summary>其他非流动负债 [T060]</summary>
    public double? Qtfldfz { get; set; }

    /// <summary>非流动负债合计 [T061]</summary>
    public double? Fldfzhj { get; set; }

    /// <summary>负债合计 [T062]</summary>
    public double? Fzhj { get; set; }

    /// <summary>实收资本(或股本) [T063]</summary>
    public double? Sszbhgb { get; set; }

    /// <summary>资本公积金 [T064]</summary>
    public double? Zbgjj { get; set; }

    /// <summary>盈余公积 [T065]</summary>
    public double? Yygj { get; set; }

    /// <summary>减：库存股 [T066]</summary>
    public double? Jkcg { get; set; }

    /// <summary>未分配利润 [T067]</summary>
    public double? Wfplr { get; set; }

    /// <summary>少数股东权益 [T068]</summary>
    public double? Ssgdqy { get; set; }

    /// <summary>所有者权益(或股东权益)合计 [T071]</summary>
    public double? Syzqyhgdqyhj { get; set; }

    /// <summary>负债和股东权益合计 [T072]</summary>
    public double? Fzhdgqyhj { get; set; }

    /// <summary>归属于母公司所有者权益合计 [T077]</summary>
    public double? Gsymgssyzqyhj { get; set; }

    /// <summary>其他综合收益 [T082]</summary>
    public double? Qtqysy { get; set; }

    /// <summary>递延收益-非流动负债 [T083]</summary>
    public double? Dysyfldfz { get; set; }

    /// <summary>衍生金融负债 [T097]</summary>
    public double? Ysjrfz { get; set; }

    /// <summary>长期应付职工薪酬 [T109]</summary>
    public double? Cqyfzgxc { get; set; }

    /// <summary>其他权益工具 [T110]</summary>
    public double? Qtqygj { get; set; }

    /// <summary>其中：优先股 [T111]</summary>
    public double? Qzyxg { get; set; }

    /// <summary>永续债 [T112]</summary>
    public double? Yxz { get; set; }

    /// <summary>其他权益工具投资 [T115]</summary>
    public double? Qtqygjtz { get; set; }

    /// <summary>其他非流动金融资产 [T116]</summary>
    public double? Qtfldjrzc { get; set; }

    /// <summary>应付票据及应付账款 [T118]</summary>
    public double? Yfpjjyfzk { get; set; }

    /// <summary>合同负债 [T119]</summary>
    public double? Htfz { get; set; }

    /// <summary>应收票据及应收账款 [T120]</summary>
    public double? Yspjysyk { get; set; }

    /// <summary>应收票据及应收账款 [T120_2]</summary>
    public double? Yspjysyk2 { get; set; }

    /// <summary>合同资产 [T121]</summary>
    public double? Htzc { get; set; }

    /// <summary>使用权资产 [T123]</summary>
    public double? Syqzc { get; set; }
}
