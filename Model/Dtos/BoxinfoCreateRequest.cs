using System.ComponentModel.DataAnnotations;

namespace Model.Dtos;

/// <summary>纸箱信息录入参数；主键和创建时间由服务端生成。</summary>
public class BoxinfoCreateRequest
{
    [Range(1, int.MaxValue, ErrorMessage = "工位号必须为正整数")]
    public int? StationId { get; set; }

    [Required(ErrorMessage = "请输入纸箱规格名称")]
    [StringLength(100, ErrorMessage = "纸箱规格名称最多 100 个字符")]
    public string? BoxSpecName { get; set; }
    /// <summary>WMS 物料代码。通过该值查找 PLC 使用的纸箱规格。</summary>
    [StringLength(64, ErrorMessage = "物料代码最多 64 个字符")]
    public string? MaterialCode { get; set; }

    /// <summary>PLC 产品编号，正 Int16。</summary>
    [Range(1, short.MaxValue, ErrorMessage = "PLC 产品编号须为 1～32767 的整数")]
    public short? PlcProductType { get; set; }

    /// <summary>下发到 PLC 产品区的箱码。</summary>
    [StringLength(10, ErrorMessage = "产品箱码最多 10 个字符")]
    [RegularExpression("^[ -~]*$", ErrorMessage = "产品箱码须为可打印 ASCII 字符")]
    public string? ProductBoxCode { get; set; }

    [RegularExpression("^(左侧|右侧)$", ErrorMessage = "拆垛位置只能为左侧或右侧")]
    public string? UnloadingPosition { get; set; }

    [Range(1, int.MaxValue, ErrorMessage = "纸箱长度必须为正整数")]
    public int BoxLength { get; set; }
    [Range(1, int.MaxValue, ErrorMessage = "纸箱宽度必须为正整数")]
    public int BoxWidth { get; set; }
    [Range(1, int.MaxValue, ErrorMessage = "纸箱高度必须为正整数")]
    public int BoxHeight { get; set; }
    public int XOffset { get; set; }
    public int YOffset { get; set; }
    public int ZOffset { get; set; }
    [StringLength(255)]
    public string? BackupField1 { get; set; }
    [StringLength(255)]
    public string? BackupField2 { get; set; }
    [StringLength(255)]
    public string? BackupField3 { get; set; }
    [StringLength(255)]
    public string? BackupField4 { get; set; }
}
