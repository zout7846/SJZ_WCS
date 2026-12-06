using SqlSugar;

namespace Model.Tasks
{
    /// <summary>
    /// 一个拆垛工位的现场参数。四组业务按 PLC 编码读取各自记录，界面修改后下一轮生效。
    /// 顶升接货工位尚未确认时留空；异常口初始化为用户确认的本站群拣选口。
    /// </summary>
    // 旧库的工位避让坐标保留供历史核对，CodeFirst 只维护当前模型的列。
    [SugarTable("destackerstationsetting", IsDisabledDelete = true)]
    public class DestackerStationSetting
    {
        [SugarColumn(IsPrimaryKey = true)]
        public int StationNo { get; set; }
        // 固定设备归属，不允许前端把工位串到其他组。
        public string PlcCode { get; set; } = "";
        public string RgvCode { get; set; } = "";
        // 新增记录默认不启用，配置完成后通过前端开启；WMS空方法仍会保持等待。
        public bool Enabled { get; set; }
        // WMS查询参数占位，实际订单来源待WMS接口确定。
        public string OrderNo { get; set; } = "";
        // 接货目的地是物理顶升工位号，不能拿拆垛工位号自动代替。
        [SugarColumn(IsNullable = true)]
        public int? PickupStation { get; set; }
        // 托盘码不匹配时的送货目的地，可改；初始为本站群xx01拣选口。
        [SugarColumn(IsNullable = true)]
        public int? ExceptionStation { get; set; }
        // 三个开关默认开启。只控制后续下发的数据，不在保存配置时直接写 PLC。
        public bool EnableBoxCode { get; set; } = true;
        public bool EnableRegulatoryCode { get; set; } = true;
        public bool EnableThreeDates { get; set; } = true;
    }

    /// <summary>读取一个工位的 16 字节 DB600 信息，不使用其他工位或过期整块快照。</summary>
    public class DestackerStationState
    {
        public bool Idle { get; set; }
        public bool RequestOutToRgv { get; set; }
        public string LiftPalletNo { get; set; } = "";
        public short RequestFlag { get; set; }
    }

    /// <summary>本工位的产品信息申请，String[10]加Int标志，共14字节。</summary>
    public class DestackerProductRequest
    {
        public string PalletNo { get; set; } = "";
        public short RequestFlag { get; set; }
    }

    /// <summary>从出库进度查询得到的订单信息。</summary>
    public class WmsOrderResponse
    {
        public string Code { get; set; } = "";
        public string Message { get; set; } = "";
        public string OrderNo { get; set; } = "";
        public string OrderStatus { get; set; } = "";
    }

    /// <summary>
    /// WMS 托盘任务和本地 PLC 物料参数合并后的结果。
    /// </summary>
    public class WmsPalletResponse
    {
        public string Code { get; set; } = "";
        public string Message { get; set; } = "";
        public string PalletCode { get; set; } = "";
        public string OrderNo { get; set; } = "";
        public string ProductName { get; set; } = "";
        public long WmsTaskId { get; set; }
        public string? Unit { get; set; }
        public int ConfirmedQuantity { get; set; }
        public bool? ScanRequired { get; set; }
        public bool? IsExport { get; set; }
        public string ProductBoxCode { get; set; } = "";
        public short? PalletType { get; set; }
        public short? ProductType { get; set; }
        public short? WholePallet { get; set; }
        public short? PalletBoxCount { get; set; }
        public short? DestackBoxCount { get; set; }
        public short? CartonLength { get; set; }
        public short? CartonWidth { get; set; }
        public short? CartonHeight { get; set; }
        public short? GrabOffsetX { get; set; }
        public short? GrabOffsetY { get; set; }
        public short? GrabOffsetZ { get; set; }
        public short Reserved1 { get; set; }
        public short Reserved2 { get; set; }
        public short Reserved3 { get; set; }
        public short Reserved4 { get; set; }
        // 保存WMS箱码供后续扫码校验，当前PLC拆垛业务区没有箱码数组，不往未定义地址写入。
        public string[] BoxCodes { get; set; } = Array.Empty<string>();
    }
}
