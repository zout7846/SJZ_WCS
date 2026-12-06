namespace Model.PLC
{
    /// <summary>一台 PLC 的实时状态快照，供接口/界面展示</summary>
    public class PlcStatus
    {
        public string Name { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string DeviceType { get; set; } = "";
        public int DeviceNo { get; set; }
        public string Ip { get; set; } = "";

        // 通讯协议
        public string Protocol { get; set; } = "";

        public string CpuType { get; set; } = "";
        public int Port { get; set; }
        public int Rack { get; set; }
        public int Slot { get; set; }

        // 上位机读取 PLC 的 DB 块号（PLC → WCS）
        public int ReadDbNumber { get; set; }

        // 上位机写入 PLC 的 DB 块号（WCS → PLC）
        public int WriteDbNumber { get; set; }

        // 设备监控使用 RGV 专用映射展示 DB20/21/22，不套用拆垛读写区。
        public Model.RGV.RgvProtocolConfig? Rgv { get; set; }

        // S7.Net 报告的会话连接状态，不是 Ping 结果，也不表示已观察到心跳翻转。
        // 心跳失败会主动关闭会话，随后此状态变为 false。
        public bool IsConnected { get; set; }

        // 最近的连接、断开或心跳故障。新连接成功或主动断开成功时清空。
        public string LastError { get; set; } = "";

        // 最近的 DB 读写或心跳故障，普通 DB 读写成功时清空。
        // 普通地址错误与心跳错误处理不同：心跳错误还会主动关闭会话。
        public string LastCommunicationError { get; set; } = "";

        // 最近一次连接时的网络探测结果
        public string LastPingResult { get; set; } = "尚未检测";

        // 最近一次连接成功的时间
        public DateTime? LastConnectTime { get; set; }

        /// <summary>最近一次成功采样并回环的心跳值；null 表示尚未采样或会话已释放。</summary>
        public bool? HeartbeatValue { get; set; }
        /// <summary>已观察到心跳翻转且回写成功；首次采样、断开和故障时为 false。RGV 不使用此判断。</summary>
        public bool HeartbeatHealthy { get; set; }
        /// <summary>尚未检测、等待 PLC 心跳翻转或具体故障原因；心跳正常时为空字符串。</summary>
        public string HeartbeatError { get; set; } = "尚未检测";
        /// <summary>最近一次观察到翻转的本地时间；首次采样不设置，会话关闭时清空，不用于超时计算。</summary>
        public DateTime? LastHeartbeatChangeTime { get; set; }
    }
}
