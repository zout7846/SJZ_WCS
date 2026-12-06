using System;
using System.Collections.Generic;
using System.Text;
using SqlSugar;

namespace Model.Entities
{
    [SugarTable("boxinfo")]
    [SugarIndex("uk_boxinfo_materialcode", nameof(MaterialCode), OrderByType.Asc, IsUnique = true)]
    public class Boxinfo
    {
        //ID
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
        public int Id { get; set; }
        //工位号
        [SugarColumn(IsNullable = true)]
        public int? StationId { get; set; }
        //纸箱规格名称：新增时必填且唯一；保留可空列以兼容历史记录。
        [SugarColumn(Length = 100, IsNullable = true)]
        public string? BoxSpecName { get; set; } = "";
        // WMS 物料代码，全库唯一。历史规格可留空，绑定代码后才参与 WMS 查找。
        [SugarColumn(Length = 64, IsNullable = true)]
        public string? MaterialCode { get; set; }
        // PLC 产品枚举。材料名称与枚举值的对应由现场产品资料维护。
        [SugarColumn(IsNullable = true)]
        public short? PlcProductType { get; set; }
        [SugarColumn(Length = 10, IsNullable = true)]
        public string? ProductBoxCode { get; set; }
        //拆垛位置（左侧,右侧）
        [SugarColumn(Length = 10, IsNullable = true)]
        public string? UnloadingPosition { get; set; } = "";
        //纸箱长度
        public int BoxLength { get; set; }
        //纸箱宽度
        public int BoxWidth { get; set; }
        //纸箱高度
        public int BoxHeight { get; set; }
        //X轴抓取偏移量
        public int XOffset { get; set; }
        //Y轴抓取偏移量
        public int YOffset { get; set; }
        //Z轴抓取偏移量
        public int ZOffset { get; set; }
        //备用字段1
        [SugarColumn(Length = 255, IsNullable = true)]
        public string? BackupField1 { get; set; }
        //备用字段2
        [SugarColumn(Length = 255, IsNullable = true)]
        public string? BackupField2 { get; set; }
        //备用字段3
        [SugarColumn(Length = 255, IsNullable = true)]
        public string? BackupField3 { get; set; }
        //备用字段4
        [SugarColumn(Length = 255, IsNullable = true)]
        public string? BackupField4 { get; set; }
        //日期时间
        public DateTime CreateTime { get; set; }
    }
}
