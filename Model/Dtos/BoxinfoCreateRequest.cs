using System.ComponentModel.DataAnnotations;

namespace Model.Dtos;

/// <summary>纸箱信息录入参数；主键、创建时间和 PLC 产品编号由服务端生成。</summary>
public class BoxinfoCreateRequest
{
    [Required(ErrorMessage = "请输入纸箱规格名称")]
    [StringLength(100, ErrorMessage = "纸箱规格名称最多 100 个字符")]
    public string? BoxSpecName { get; set; }
    /// <summary>WMS 物料代码。通过该值查找 PLC 使用的纸箱规格。</summary>
    [StringLength(64, ErrorMessage = "物料代码最多 64 个字符")]
    public string? MaterialCode { get; set; }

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
