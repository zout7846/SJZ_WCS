using Model.PLC;

namespace Interface.PLC
{
    /// <summary>
    /// PLC 服务（业务层唯一入口）：统一管理所有 PLC/RGV 的 S7 连接、DB 读写、后台采集快照、发送缓存。
    /// <para>
    /// 原来拆成了 IPlcClient / IPlcManager / IPlcSnapshotService / IPlcSendMsgService 四个接口，
    /// 对这个规模的项目过度设计了；现在合并成一个服务，Controller、任务调度、后台服务都只依赖它。
    /// </para>
    /// <para>
    /// 约定：读 DB 用 <see cref="ReadDbAsync"/>，写 DB 用 <see cref="WriteDbAsync"/>；
    /// 后台采集的数据通过 <see cref="GetSnapshot"/> / <see cref="GetSnapshots"/> 直接从内存取，不再访问 S7。
    /// </para>
    /// </summary>
    public interface IPlcService
    {
        /// <summary>全部 PLC 和 RGV 配置（从数据库加载）</summary>
        IReadOnlyList<PlcConfig> GetConfigs();

        /// <summary>按设备编码取配置，找不到返回 null</summary>
        /// <param name="name">设备编码，如 PLC1、RGV01</param>
        PlcConfig? GetConfig(string name);

        /// <summary>全部设备的配置 + 实时连接状态</summary>
        IReadOnlyList<PlcStatus> GetAllStatus();

        /// <summary>单台设备的配置 + 实时连接状态，找不到返回 null</summary>
        /// <param name="name">设备编码</param>
        PlcStatus? GetStatus(string name);

        /// <summary>设备当前是否已连接</summary>
        /// <param name="name">设备编码</param>
        bool IsConnected(string name);

        /// <summary>连接一台设备；IP 为空或连接失败返回 false，失败原因见 <see cref="GetStatus"/> 的 LastError</summary>
        /// <param name="name">设备编码</param>
        /// <param name="cancellationToken">取消令牌</param>
        Task<bool> ConnectAsync(string name, CancellationToken cancellationToken = default);

        /// <summary>断开一台设备（等待后台自动重连的请先关闭 PlcSettings:AutoReconnect）</summary>
        /// <param name="name">设备编码</param>
        /// <param name="cancellationToken">取消令牌</param>
        Task DisconnectAsync(string name, CancellationToken cancellationToken = default);

        /// <summary>读取 DB 块原始字节</summary>
        /// <param name="name">设备编码</param>
        /// <param name="dbNumber">DB 块号</param>
        /// <param name="startByte">起始字节</param>
        /// <param name="length">读取长度</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <param name="writeLog">是否写设备交互日志；后台轮询传 false，避免刷日志</param>
        Task<PlcReadResult> ReadDbAsync(string name, int dbNumber, int startByte, int length,
            CancellationToken cancellationToken = default, bool writeLog = true);

        /// <summary>向 DB 块写入原始字节</summary>
        /// <param name="name">设备编码</param>
        /// <param name="dbNumber">DB 块号</param>
        /// <param name="startByte">起始字节</param>
        /// <param name="data">要写入的字节</param>
        /// <param name="cancellationToken">取消令牌</param>
        Task<PlcWriteResult> WriteDbAsync(string name, int dbNumber, int startByte, byte[] data,
            CancellationToken cancellationToken = default);

        /// <summary>取一台 PLC 的实时快照（后台采集，内存读取，不访问 S7）</summary>
        /// <param name="plccode">设备编码</param>
        PlcSnapshot? GetSnapshot(string plccode);

        /// <summary>取全部 PLC 的实时快照</summary>
        IReadOnlyList<PlcSnapshot> GetSnapshots();

        /// <summary>仅维护指定设备：独立重连、心跳、采集及发送队列，禁止依赖其他组完成。</summary>
        Task MaintainDeviceAsync(string name, bool reconnect, bool poll, bool send,
            int heartbeatTimeoutMs, int batchSize, CancellationToken token);

        /// <summary>
        /// 写入一条「整块字节数组」发送缓存（先落库再发送），返回主键。
        /// 业务下发请改用 <see cref="EnqueueSignal"/>；本方法保留原始字节发送能力；新拆垛业务按新版点位下发。
        /// </summary>
        /// <param name="plccode">目标设备编码</param>
        /// <param name="dbnumber">目标 DB 号</param>
        /// <param name="startbyte">起始字节</param>
        /// <param name="payload">要写入的字节</param>
        /// <param name="businesstype">业务类型（可空）</param>
        /// <param name="businessid">关联业务号（可空）</param>
        long Enqueue(string plccode, int dbnumber, int startbyte, byte[] payload,
            string? businesstype = null, string? businessid = null);

        /// <summary>
        /// 按点位入队（业务下发的默认方式）：只记录「工位号 + 信号名 + 值」，
        /// 后台下发时使用代码点位定位偏移并按位写入，失败自动重试。
        /// </summary>
        /// <param name="plccode">目标设备编码</param>
        /// <param name="stationno">工位号（如 6105；扫码等无工位信号使用 0）</param>
        /// <param name="signalname">信号名称（与点位表 signalname 一致）</param>
        /// <param name="value">写入值：bool 用 true/false 或 1/0，int 用十进制，string 直接传文本</param>
        /// <param name="businesstype">业务类型（可空）</param>
        /// <param name="businessid">关联业务号（可空）</param>
        /// <param name="dbNumber">
        /// DB 号消歧：协议中部分信号在 DB500/DB600 同名同工位（如「左侧托盘号」）。
        /// 传 &gt;0 时精确定位；传 0（默认）时优先写入块 DB500。
        /// </param>
        long EnqueueSignal(string plccode, int stationno, string signalname, string value,
            string? businesstype = null, string? businessid = null, int dbNumber = 0);

        /// <summary>重试尚未成功的记录，恢复待发送状态。</summary>
        /// <param name="id">缓存记录主键</param>
        bool RetrySendMsg(long id);

        /// <summary>将已发送的报文另行入队，返回新记录主键。原记录不存在时返回 null。</summary>
        long? ResendSentMsg(long id);

        /// <summary>查询信号点位配置（来自代码协议定义）；plccode 为空时返回全部</summary>
        /// <param name="plccode">设备编码，如 PLC1；不传返回全部</param>
        IReadOnlyList<SignalPoint> GetSignalPoints(string? plccode = null);

        /// <summary>按工位号 + 信号名读取单个点位（只按偏移量+长度读，不整块读）</summary>
        /// <param name="plccode">设备编码</param>
        /// <param name="stationNo">工位号</param>
        /// <param name="signalName">信号名称</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <param name="dbNumber">DB 号消歧，传 0 时优先写入块 DB500</param>
        Task<SignalValue> ReadSignalAsync(string plccode, int stationNo, string signalName,
            CancellationToken cancellationToken = default, int dbNumber = 0);

        /// <summary>按工位号 + 信号名写入单个点位（bool 会先读同字节再改位，不覆盖其他信号）</summary>
        /// <param name="plccode">设备编码</param>
        /// <param name="stationNo">工位号</param>
        /// <param name="signalName">信号名称</param>
        /// <param name="value">值：bool 用 true/false 或 1/0，int 用十进制，string 直接传文本</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <param name="dbNumber">DB 号消歧，传 0 时优先写入块 DB500</param>
        Task<PlcWriteResult> WriteSignalAsync(string plccode, int stationNo, string signalName, string value,
            CancellationToken cancellationToken = default, int dbNumber = 0);

        /// <summary>
        /// 把整块 DB 数据按点位配置切片后逐点位写入（不整块覆盖）。
        /// 新版 DB500 仅写拆垛位和扫码信息；每组收到标志位在该组数据之后写入。
        /// </summary>
        /// <param name="name">设备编码</param>
        /// <param name="dbNumber">DB 块号</param>
        /// <param name="data">完整的 DB 块数据</param>
        /// <param name="cancellationToken">取消令牌</param>
        Task<PlcWriteResult> WriteDbByPointsAsync(string name, int dbNumber, byte[] data,
            CancellationToken cancellationToken = default);

    }
}
