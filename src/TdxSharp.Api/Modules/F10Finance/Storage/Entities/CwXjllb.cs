using System.ComponentModel.DataAnnotations;
    using System.ComponentModel.DataAnnotations.Schema;
namespace TdxSharp.Api.Modules.F10Finance.Storage;
/// <summary>CwXjllb 宽表（主键 symbol+report_date，来源 TQLEX xjllb）</summary>
public class CwXjllb
{
    [Column("symbol")]
    [MaxLength(12)]
    public string Symbol { get; set; } = "";

    [Column("report_date")]
    public DateOnly ReportDate { get; set; }

    /// <summary>销售商品、提供劳务收到的现金 [T008]</summary>
    public double? Xssptglwsddxj { get; set; }

    /// <summary>收到的税费与返还 [T009]</summary>
    public double? Sddsfyfh { get; set; }

    /// <summary>收到其他与经营活动有关的现金 [T010]</summary>
    public double? Sdqtyjyhdygdxj { get; set; }

    /// <summary>经营活动现金流入小计 [T011]</summary>
    public double? Jyhdxjlrxj { get; set; }

    /// <summary>购买商品、接受劳务支付的现金 [T012]</summary>
    public double? Gmspjslwzfdxj { get; set; }

    /// <summary>支付给职工以及为职工支付的现金 [T013]</summary>
    public double? Zfgzgyjwzgzfdxj { get; set; }

    /// <summary>支付的各项税费 [T014]</summary>
    public double? Zfdgxsf { get; set; }

    /// <summary>支付其他与经营活动有关的现金 [T015]</summary>
    public double? Zfqtyjyhdygdxj { get; set; }

    /// <summary>经营活动现金流出小计 [T016]</summary>
    public double? Jyhdxjlcxj { get; set; }

    /// <summary>经营活动产生的现金流量净额 [T017]</summary>
    public double? Jyhdcsdxjllje { get; set; }

    /// <summary>收回投资收到的现金 [T018]</summary>
    public double? Shtzsddxj { get; set; }

    /// <summary>取得投资收益收到的现金 [T019]</summary>
    public double? Qdtzsysddxj { get; set; }

    /// <summary>处置固定资产、无形资产和其他长期资产收回的现金净额 [T020]</summary>
    public double? Czgdzcwxzchqtcqzcshdxjje { get; set; }

    /// <summary>处置子公司及其他营业单位收到的现金净额 [T021]</summary>
    public double? Czzgsjqtyydwsddxjje { get; set; }

    /// <summary>收到其他与投资活动有关的现金 [T022]</summary>
    public double? Sdqtytzhdygdxj { get; set; }

    /// <summary>投资活动现金流入小计 [T023]</summary>
    public double? Tzhdxjlrxj { get; set; }

    /// <summary>购建固定资产、无形资产和其他长期资产支付的现金 [T024]</summary>
    public double? Gjgdzcwxzchqtcqzczfdxj { get; set; }

    /// <summary>投资支付的现金 [T025]</summary>
    public double? Tzzfdxj { get; set; }

    /// <summary>取得子公司及其他营业单位支付的现金净额 [T026]</summary>
    public double? Qdzgsjqtyydwzfdxjje { get; set; }

    /// <summary>支付其他与投资活动有关的现金 [T027]</summary>
    public double? Zfqtytzhdygdxj { get; set; }

    /// <summary>投资活动现金流出小计 [T028]</summary>
    public double? Tzhdxjlcxj { get; set; }

    /// <summary>投资活动产生的现金流量净额 [T029]</summary>
    public double? Tzhdcsdxjllje { get; set; }

    /// <summary>吸收投资收到现金 [T030]</summary>
    public double? Xstzsdxj { get; set; }

    /// <summary>取得借款的现金 [T031]</summary>
    public double? Qdjkdxj { get; set; }

    /// <summary>收到其他与筹资活动有关的现金 [T032]</summary>
    public double? Sdqtyczhdygdxj { get; set; }

    /// <summary>筹资活动现金流入小计 [T033]</summary>
    public double? Czhdxjlrxj { get; set; }

    /// <summary>偿还债务支付的现金 [T034]</summary>
    public double? Chzwzfdxj { get; set; }

    /// <summary>分配股利、利润或偿付利息支付的现金 [T035]</summary>
    public double? Fpgllrhcflxzfdxj { get; set; }

    /// <summary>支付其他与筹资活动有关的现金 [T036]</summary>
    public double? Zfqtyczhdygdxj { get; set; }

    /// <summary>筹资活动现金流出小计 [T037]</summary>
    public double? Czhdxjlcxj { get; set; }

    /// <summary>筹资活动产生的现金流量净额 [T038]</summary>
    public double? Czhdcsdxjllje { get; set; }

    /// <summary>四、汇率变动对现金的影响 [T039]</summary>
    public double? Shlbddxjdyx { get; set; }

    /// <summary>五、现金及现金等价物净增加额 [T041]</summary>
    public double? Wxjjxjdjwjzje { get; set; }

    /// <summary>加：期初现金及现金等价物余额 [T042]</summary>
    public double? Jqcxjjxjdjwye { get; set; }

    /// <summary>六、期末现金及现金等价物余额 [T043]</summary>
    public double? Lqmxjjxjdjwye { get; set; }

    /// <summary>净利润 [T046]</summary>
    public double? Jlr { get; set; }

    /// <summary>加：资产减值准备 [T047]</summary>
    public double? Jzcjzzb { get; set; }

    /// <summary>固定资产折旧、油气资产折耗、生产性生物资产折旧 [T048]</summary>
    public double? Gdzczjyqzcshscxswzczj { get; set; }

    /// <summary>无形资产摊销 [T049]</summary>
    public double? Wxzctx { get; set; }

    /// <summary>长期待摊费用摊销 [T050]</summary>
    public double? Cqdtfytx { get; set; }

    /// <summary>处置固定资产、无形资产和其他长期资产的损失 [T051]</summary>
    public double? Czgdzcwxzchqtcqzcdss { get; set; }

    /// <summary>固定资产报废损失 [T052]</summary>
    public double? Gdzcbfss { get; set; }

    /// <summary>公允价值变动损失 [T053]</summary>
    public double? Gyjzbdss { get; set; }

    /// <summary>财务费用 [T054]</summary>
    public double? Cwfy { get; set; }

    /// <summary>投资损失 [T055]</summary>
    public double? Tzss { get; set; }

    /// <summary>递延所得税资产减少 [T056]</summary>
    public double? Dysdszcjs { get; set; }

    /// <summary>递延所得税负债增加 [T057]</summary>
    public double? Dysdsfzzj { get; set; }

    /// <summary>存货的减少 [T058]</summary>
    public double? Chdjs { get; set; }

    /// <summary>经营性应收项目的减少 [T059]</summary>
    public double? Jyxysxmdjs { get; set; }

    /// <summary>经营性应付项目的增加 [T060]</summary>
    public double? Jyxyfxmdzj { get; set; }

    /// <summary>其他 [T061]</summary>
    public double? Qt { get; set; }

    /// <summary>间接法-经营活动产生的现金流量净额 [T062]</summary>
    public double? Jjfjyhdcsdxjllje { get; set; }

    /// <summary>归属于少数股东的综合收益总额 [T063]</summary>
    public double? Gyssgdzhysrze { get; set; }

    /// <summary>债务转为资本 [T064]</summary>
    public double? Zwzwzb { get; set; }

    /// <summary>一年内到期的可转换公司债券 [T065]</summary>
    public double? Ynndqdkzhgszq { get; set; }

    /// <summary>融资租入固定资产 [T066]</summary>
    public double? Rzzrgdzc { get; set; }

    /// <summary>信用减值损失 [T067]</summary>
    public double? Xyjzss2 { get; set; }

    /// <summary>现金的期末余额 [T068]</summary>
    public double? Xjdqmye { get; set; }

    /// <summary>减：现金的期初余额 [T069]</summary>
    public double? Jxjdqcye { get; set; }

    /// <summary>加：现金等价物的期末余额 [T070]</summary>
    public double? Jxjdjwdqmye { get; set; }

    /// <summary>减：现金等价物的期初余额 [T071]</summary>
    public double? Jxjdjwdqcye { get; set; }

    /// <summary>间接法-现金及现金等价物净增加额 [T073]</summary>
    public double? Jjfxjjxjdjwjzje { get; set; }

    /// <summary>发行债券收到的现金 [T078]</summary>
    public double? Fxzqsddxj { get; set; }

    /// <summary>其中：子公司吸收少数股东投资收到的现金(元) [T095]</summary>
    public double? Qzzgsxsssgdtzsddxjy { get; set; }

    /// <summary>其中：子公司支付给少数股东的股利、利润 [T096]</summary>
    public double? Qzzgszfgssgddgllr { get; set; }

    /// <summary>信用减值损失 [T098]</summary>
    public double? Xyjzss { get; set; }

    /// <summary>使用权资产摊销 [T108]</summary>
    public double? Syqzctx { get; set; }

    /// <summary>单季销售商品、提供劳务收到的现金 [T008_dj]</summary>
    public double? XssptglwsddxjDj { get; set; }

    /// <summary>单季收到的税费与返还 [T009_dj]</summary>
    public double? SddsfyfhDj { get; set; }

    /// <summary>单季收到其他与经营活动有关的现金 [T010_dj]</summary>
    public double? SdqtyjyhdygdxjDj { get; set; }

    /// <summary>单季经营活动现金流入小计 [T011_dj]</summary>
    public double? JyhdxjlrxjDj { get; set; }

    /// <summary>单季购买商品、接受劳务支付的现金 [T012_dj]</summary>
    public double? GmspjslwzfdxjDj { get; set; }

    /// <summary>单季支付给职工以及为职工支付的现金 [T013_dj]</summary>
    public double? ZfgzgyjwzgzfdxjDj { get; set; }

    /// <summary>单季支付的各项税费 [T014_dj]</summary>
    public double? ZfdgxsfDj { get; set; }

    /// <summary>单季支付其他与经营活动有关的现金 [T015_dj]</summary>
    public double? ZfqtyjyhdygdxjDj { get; set; }

    /// <summary>单季经营活动现金流出小计 [T016_dj]</summary>
    public double? JyhdxjlcxjDj { get; set; }

    /// <summary>单季经营活动产生的现金流量净额 [T017_dj]</summary>
    public double? JyhdcsdxjlljeDj { get; set; }

    /// <summary>单季收回投资收到的现金 [T018_dj]</summary>
    public double? ShtzsddxjDj { get; set; }

    /// <summary>单季取得投资收益收到的现金 [T019_dj]</summary>
    public double? QdtzsysddxjDj { get; set; }

    /// <summary>单季处置固定资产、无形资产和其他长期资产收回的现金净额 [T020_dj]</summary>
    public double? CzgdzcwxzchqtcqzcshdxjjeDj { get; set; }

    /// <summary>单季处置子公司及其他营业单位收到的现金净额 [T021_dj]</summary>
    public double? CzzgsjqtyydwsddxjjeDj { get; set; }

    /// <summary>单季收到其他与投资活动有关的现金 [T022_dj]</summary>
    public double? SdqtytzhdygdxjDj { get; set; }

    /// <summary>单季投资活动现金流入小计 [T023_dj]</summary>
    public double? TzhdxjlrxjDj { get; set; }

    /// <summary>单季购建固定资产、无形资产和其他长期资产支付的现金 [T024_dj]</summary>
    public double? GjgdzcwxzchqtcqzczfdxjDj { get; set; }

    /// <summary>单季投资支付的现金 [T025_dj]</summary>
    public double? TzzfdxjDj { get; set; }

    /// <summary>单季取得子公司及其他营业单位支付的现金净额 [T026_dj]</summary>
    public double? QdzgsjqtyydwzfdxjjeDj { get; set; }

    /// <summary>单季支付其他与投资活动有关的现金 [T027_dj]</summary>
    public double? ZfqtytzhdygdxjDj { get; set; }

    /// <summary>单季投资活动现金流出小计 [T028_dj]</summary>
    public double? TzhdxjlcxjDj { get; set; }

    /// <summary>单季投资活动产生的现金流量净额 [T029_dj]</summary>
    public double? TzhdcsdxjlljeDj { get; set; }

    /// <summary>单季吸收投资收到现金 [T030_dj]</summary>
    public double? XstzsdxjDj { get; set; }

    /// <summary>单季取得借款的现金 [T031_dj]</summary>
    public double? QdjkdxjDj { get; set; }

    /// <summary>单季收到其他与筹资活动有关的现金 [T032_dj]</summary>
    public double? SdqtyczhdygdxjDj { get; set; }

    /// <summary>单季筹资活动现金流入小计 [T033_dj]</summary>
    public double? CzhdxjlrxjDj { get; set; }

    /// <summary>单季偿还债务支付的现金 [T034_dj]</summary>
    public double? ChzwzfdxjDj { get; set; }

    /// <summary>单季分配股利、利润或偿付利息支付的现金 [T035_dj]</summary>
    public double? FpgllrhcflxzfdxjDj { get; set; }

    /// <summary>单季支付其他与筹资活动有关的现金 [T036_dj]</summary>
    public double? ZfqtyczhdygdxjDj { get; set; }

    /// <summary>单季筹资活动现金流出小计 [T037_dj]</summary>
    public double? CzhdxjlcxjDj { get; set; }

    /// <summary>单季筹资活动产生的现金流量净额 [T038_dj]</summary>
    public double? CzhdcsdxjlljeDj { get; set; }

    /// <summary>单季四、汇率变动对现金的影响 [T039_dj]</summary>
    public double? ShlbddxjdyxDj { get; set; }

    /// <summary>单季五、现金及现金等价物净增加额 [T041_dj]</summary>
    public double? WxjjxjdjwjzjeDj { get; set; }

    /// <summary>单季加：期初现金及现金等价物余额 [T042_dj]</summary>
    public double? JqcxjjxjdjwyeDj { get; set; }

    /// <summary>单季六、期末现金及现金等价物余额 [T043_dj]</summary>
    public double? LqmxjjxjdjwyeDj { get; set; }

    /// <summary>单季净利润 [T046_dj]</summary>
    public double? JlrDj { get; set; }

    /// <summary>单季加：资产减值准备 [T047_dj]</summary>
    public double? JzcjzzbDj { get; set; }

    /// <summary>单季固定资产折旧、油气资产折耗、生产性生物资产折旧 [T048_dj]</summary>
    public double? GdzczjyqzcshscxswzczjDj { get; set; }

    /// <summary>单季无形资产摊销 [T049_dj]</summary>
    public double? WxzctxDj { get; set; }

    /// <summary>单季长期待摊费用摊销 [T050_dj]</summary>
    public double? CqdtfytxDj { get; set; }

    /// <summary>单季处置固定资产、无形资产和其他长期资产的损失 [T051_dj]</summary>
    public double? CzgdzcwxzchqtcqzcdssDj { get; set; }

    /// <summary>单季固定资产报废损失 [T052_dj]</summary>
    public double? GdzcbfssDj { get; set; }

    /// <summary>单季公允价值变动损失 [T053_dj]</summary>
    public double? GyjzbdssDj { get; set; }

    /// <summary>单季财务费用 [T054_dj]</summary>
    public double? CwfyDj { get; set; }

    /// <summary>单季投资损失 [T055_dj]</summary>
    public double? TzssDj { get; set; }

    /// <summary>单季递延所得税资产减少 [T056_dj]</summary>
    public double? DysdszcjsDj { get; set; }

    /// <summary>单季递延所得税负债增加 [T057_dj]</summary>
    public double? DysdsfzzjDj { get; set; }

    /// <summary>单季存货的减少 [T058_dj]</summary>
    public double? ChdjsDj { get; set; }

    /// <summary>单季经营性应收项目的减少 [T059_dj]</summary>
    public double? JyxysxmdjsDj { get; set; }

    /// <summary>单季经营性应付项目的增加 [T060_dj]</summary>
    public double? JyxyfxmdzjDj { get; set; }

    /// <summary>单季其他 [T061_dj]</summary>
    public double? QtDj { get; set; }

    /// <summary>单季间接法-经营活动产生的现金流量净额 [T062_dj]</summary>
    public double? JjfjyhdcsdxjlljeDj { get; set; }

    /// <summary>单季归属于少数股东的综合收益总额 [T063_dj]</summary>
    public double? GyssgdzhysrzeDj { get; set; }

    /// <summary>单季债务转为资本 [T064_dj]</summary>
    public double? ZwzwzbDj { get; set; }

    /// <summary>单季一年内到期的可转换公司债券 [T065_dj]</summary>
    public double? YnndqdkzhgszqDj { get; set; }

    /// <summary>单季融资租入固定资产 [T066_dj]</summary>
    public double? RzzrgdzcDj { get; set; }

    /// <summary>单季信用减值损失 [T067_dj]</summary>
    public double? Xyjzss2Dj { get; set; }

    /// <summary>单季现金的期末余额 [T068_dj]</summary>
    public double? XjdqmyeDj { get; set; }

    /// <summary>单季减：现金的期初余额 [T069_dj]</summary>
    public double? JxjdqcyeDj { get; set; }

    /// <summary>单季加：现金等价物的期末余额 [T070_dj]</summary>
    public double? JxjdjwdqmyeDj { get; set; }

    /// <summary>单季减：现金等价物的期初余额 [T071_dj]</summary>
    public double? JxjdjwdqcyeDj { get; set; }

    /// <summary>单季间接法-现金及现金等价物净增加额 [T073_dj]</summary>
    public double? JjfxjjxjdjwjzjeDj { get; set; }

    /// <summary>单季发行债券收到的现金 [T078_dj]</summary>
    public double? FxzqsddxjDj { get; set; }

    /// <summary>单季其中：子公司吸收少数股东投资收到的现金(元) [T095_dj]</summary>
    public double? QzzgsxsssgdtzsddxjyDj { get; set; }

    /// <summary>单季其中：子公司支付给少数股东的股利、利润 [T096_dj]</summary>
    public double? QzzgszfgssgddgllrDj { get; set; }

    /// <summary>单季信用减值损失 [T098_dj]</summary>
    public double? XyjzssDj { get; set; }

    /// <summary>单季使用权资产摊销 [T108_dj]</summary>
    public double? SyqzctxDj { get; set; }
}
