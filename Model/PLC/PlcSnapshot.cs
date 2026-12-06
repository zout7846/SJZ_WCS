using Model.Protocol;

namespace Model.PLC
{
    /// <summary>
    /// 一台 PLC 的实时数据快照（由后台轮询服务写入，任务调度只读内存，不再直接读 S7）。
    /// DB600 是 PLC → WCS 的状态块（PLC 主动推送，WCS 只读）；
    /// DB500 是 WCS → PLC 的指令块（本快照读回的内容用于核对下发结果）。
    /// </summary>
    public class PlcSnapshot
    {
        // 设备编码（PlcConfig.Name）
        public string Plccode { get; set; } = "";

        // 采集时连接是否正常
        public bool Connected { get; set; }

        // 每次更新自增，用于判断快照是否已刷新
        public long Version { get; set; }

        // 最近一次更新时间（本机时间）
        public DateTime UpdatedAt { get; set; }

        // DB600 解析结果；读取失败时为 null
        public DestackerDb600? Db600 { get; set; }

        // DB600 最近一次读取成功的时间
        public DateTime? Db600Time { get; set; }

        // DB600 是否读取成功
        public bool Db600Ok { get; set; }

        // 本轮 DB600 工位数据是否已同步到 StationView。
        public bool StationViewOk { get; set; }

        // DB600 最近一次读取失败的说明
        public string Db600Error { get; set; } = "";

        // DB500 解析结果；读取失败时为 null
        public DestackerDb500? Db500 { get; set; }

        // DB500 最近一次读取成功的时间
        public DateTime? Db500Time { get; set; }

        // DB500 是否读取成功
        public bool Db500Ok { get; set; }

        // DB500 最近一次读取失败的说明
        public string Db500Error { get; set; } = "";
    }
}
