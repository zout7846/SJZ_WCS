using SqlSugar;

namespace Model.Tasks
{
    /// <summary>叠盘机设置；类型由现场明确填写，不根据07/08尾号猜川字/田字。</summary>
    [SugarTable("stackerstationsetting")]
    public class StackerStationSetting
    {
        [SugarColumn(IsPrimaryKey = true)]
        public int StationNo { get; set; }
        public string PlcCode { get; set; } = "";
        public bool Enabled { get; set; }
        [SugarColumn(IsNullable = true)]
        public int? PalletType { get; set; }
    }

    /// <summary>现场坐标表；未确认统一保存xxxxx，绝不将其转换为0后发车。</summary>
    [SugarTable("plcbusinessparameter")]
    public class PlcBusinessParameter
    {
        [SugarColumn(IsPrimaryKey = true)]
        public string Code { get; set; } = "";
        public string Value { get; set; } = "xxxxx";
    }

    /// <summary>空盘组原始清单，按PLC槽位1～15保存；第15槽为本次默认底盘。</summary>
    [SugarTable("taskpalletrecord")]
    public class TaskPalletRecord
    {
        [SugarColumn(IsPrimaryKey = true)]
        public long TaskId { get; set; }
        [SugarColumn(IsPrimaryKey = true)]
        public int Slot { get; set; }
        public string PalletNo { get; set; } = "";
        public DateTime RequestedAt { get; set; }
        [SugarColumn(IsNullable = true)]
        public DateTime? InboundTime { get; set; }
    }

    public class DestackerOutRequest
    {
        public bool RequestOut { get; set; }
        public short WholePallet { get; set; }
        public short RemainingBoxes { get; set; }
        public short PalletType { get; set; }
        public string PalletNo { get; set; } = "";
        public short RequestFlag { get; set; }
    }

    public class StackerState
    {
        public bool InAllowed { get; set; }
        public bool InDone { get; set; }
        public bool PickStationIdle { get; set; }
        public bool RequestOut { get; set; }
        public short TaskType { get; set; }
        public short PalletCount { get; set; }
        public string[] PalletNos { get; set; } = new string[15];
        public short RequestFlag { get; set; }
    }
}
