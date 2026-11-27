using System.ComponentModel.DataAnnotations;
    using System.ComponentModel.DataAnnotations.Schema;
namespace TdxSharp.Api.Modules.F10Finance.Storage;
/// <summary>CwGbjg 宽表（主键 symbol+report_date，来源 TQLEX gbjg）</summary>
public class CwGbjg
{
    [Column("symbol")]
    [MaxLength(12)]
    public string Symbol { get; set; } = "";

    [Column("report_date")]
    public DateOnly ReportDate { get; set; }

    /// <summary>自由流通股本 [N010]</summary>
    public double? Zyltgb { get; set; }

    /// <summary>总股本 [T003]</summary>
    public double? Zgb { get; set; }

    /// <summary>实际流通A股 [T004]</summary>
    public double? Sjltag { get; set; }

    /// <summary>流通A股 [T010]</summary>
    public double? Ltag { get; set; }

    /// <summary>无限售条件股份 [T011]</summary>
    public double? Wxstjgf { get; set; }
}
