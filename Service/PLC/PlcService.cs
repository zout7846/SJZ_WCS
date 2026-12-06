using System.Collections.Concurrent;
using Interface.Logs;
using Interface.PLC;
using Model.Entities;
using Model.Logs;
using Model.PLC;
using Model.Protocol;
using Service.Protocol;
using SqlSugar;

namespace Service.PLC
{
    /// <summary>
    /// PLC 服务（单例）：一个类管全部 PLC/RGV 的连接、DB 读写、后台采集快照、发送缓存与重连。
    /// <para>
    /// 原来拆成 PlcManager + S7PlcClient + PlcSnapshotService + PlcSendMsgService + 4 个接口，
    /// 小项目里太绕；现在对外只有 <see cref="IPlcService"/> 一个入口，
    /// 只有 S7 的连接/读写细节放在 <see cref="S7PlcClient"/> 里，其余都合并到本类。
    /// </para>
    /// <para>
    /// 后台按设备调用 <see cref="MaintainDeviceAsync"/>，每台设备独立重连、检查心跳和处理发送队列。
    /// </para>
    /// </summary>
    public class PlcService : IPlcService
    {
        private readonly ISqlSugarClient _db;
        private readonly ILogService _logService;

        // 配置顺序（接口输出、快照顺序都按它来，按数据库加载顺序）
        private readonly List<string> _names = new List<string>();

        // 设备编码 → S7 客户端（大小写不敏感）
        private readonly Dictionary<string, S7PlcClient> _clients =
            new Dictionary<string, S7PlcClient>(StringComparer.OrdinalIgnoreCase);

        // PLC 实时快照：更新时整体替换引用，读方拿到的总是完整对象
        private readonly ConcurrentDictionary<string, PlcSnapshot> _snapshots =
            new ConcurrentDictionary<string, PlcSnapshot>(StringComparer.OrdinalIgnoreCase);

        // 保护轮询失败去重字典
        private readonly object _pollLogLock = new object();

        // 每台 PLC 每块数据最近一次的失败信息：失败原因不变就不重复写日志
        private readonly Dictionary<string, string> _lastPollErrors =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 构造 PLC 服务：按数据库设备配置创建每台设备的 S7 客户端。
        /// 设备编号重复或连接配置错误时，启动失败并报告错误。
        /// </summary>
        /// <param name="db">SqlSugar 客户端（发送缓存落库用）</param>
        /// <param name="configs">PLC 和 RGV 的数据库配置列表</param>
        /// <param name="logService">日志服务</param>
        public PlcService(ISqlSugarClient db, List<PlcConfig> configs, ILogService logService)
        {
            _db = db;
            _logService = logService;

            foreach (PlcConfig config in configs)
            {
                _clients.Add(config.Name, new S7PlcClient(config, logService));
                _names.Add(config.Name);
            }

            _logService.WriteSystem(LogRiskLevel.Low, "PLC", "Information",
                    "PLC 配置加载完成，共 " + _clients.Count + " 台：" + string.Join("、", _names));
        }

        /// <summary>全部 PLC 配置（按配置顺序）</summary>
        public IReadOnlyList<PlcConfig> GetConfigs()
        {
            List<PlcConfig> list = new List<PlcConfig>(_names.Count);
            foreach (string name in _names)
            {
                S7PlcClient client = _clients[name];
                list.Add(client.Config);
            }

            return list;
        }

        /// <summary>按设备编码取配置，找不到返回 null</summary>
        /// <param name="name">设备编码，如 PLC1、RGV01</param>
        public PlcConfig? GetConfig(string name)
        {
            S7PlcClient? client;
            if (_clients.TryGetValue(name, out client) == false)
            {
                return null;
            }

            return client.Config;
        }

        /// <summary>全部设备的配置 + 实时连接状态</summary>
        public IReadOnlyList<PlcStatus> GetAllStatus()
        {
            List<PlcStatus> list = new List<PlcStatus>(_names.Count);
            foreach (string name in _names)
            {
                list.Add(ToStatus(_clients[name]));
            }

            return list;
        }

        /// <summary>单台设备的配置 + 实时连接状态，找不到返回 null</summary>
        /// <param name="name">设备编码</param>
        public PlcStatus? GetStatus(string name)
        {
            S7PlcClient? client;
            if (_clients.TryGetValue(name, out client) == false)
            {
                return null;
            }

            return ToStatus(client);
        }

        /// <summary>设备当前是否已连接</summary>
        /// <param name="name">设备编码</param>
        public bool IsConnected(string name)
        {
            S7PlcClient? client;
            if (_clients.TryGetValue(name, out client) == false)
            {
                return false;
            }

            return client.IsConnected;
        }

        /// <summary>连接一台设备；IP 为空或连接失败返回 false，失败原因见 <see cref="GetStatus"/> 的 LastError</summary>
        /// <param name="name">设备编码</param>
        /// <param name="cancellationToken">取消令牌</param>
        public async Task<bool> ConnectAsync(string name, CancellationToken cancellationToken = default)
        {
            S7PlcClient? client;
            if (_clients.TryGetValue(name, out client) == false)
            {
                return false;
            }

            bool connected = await client.ConnectAsync(cancellationToken);
            SetConnected(name, connected);
            return connected;
        }

        /// <summary>断开一台设备</summary>
        /// <param name="name">设备编码</param>
        /// <param name="cancellationToken">取消令牌</param>
        public async Task DisconnectAsync(string name, CancellationToken cancellationToken = default)
        {
            S7PlcClient? client;
            if (_clients.TryGetValue(name, out client) == false)
            {
                return;
            }

            await client.DisconnectAsync(cancellationToken);
            SetConnected(name, client.IsConnected);
        }

        /// <summary>读取 DB 块原始字节</summary>
        /// <param name="name">设备编码</param>
        /// <param name="dbNumber">DB 块号</param>
        /// <param name="startByte">起始字节</param>
        /// <param name="length">读取长度</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <param name="writeLog">是否写设备交互日志：后台轮询传 false，避免每 500ms 刷一条日志</param>
        public async Task<PlcReadResult> ReadDbAsync(string name, int dbNumber, int startByte, int length,
            CancellationToken cancellationToken = default, bool writeLog = true)
        {
            S7PlcClient? client;
            if (_clients.TryGetValue(name, out client) == false)
            {
                PlcReadResult missing = new PlcReadResult();
                missing.Success = false;
                missing.ErrorMessage = "未找到 PLC 配置：" + name;
                return missing;
            }

            return await client.ReadDbAsync(dbNumber, startByte, length, cancellationToken, writeLog);
        }

        /// <summary>向 DB 块写入原始字节</summary>
        /// <param name="name">设备编码</param>
        /// <param name="dbNumber">DB 块号</param>
        /// <param name="startByte">起始字节</param>
        /// <param name="data">要写入的字节</param>
        /// <param name="cancellationToken">取消令牌</param>
        public async Task<PlcWriteResult> WriteDbAsync(string name, int dbNumber, int startByte, byte[] data,
            CancellationToken cancellationToken = default)
        {
            S7PlcClient? client;
            if (_clients.TryGetValue(name, out client) == false)
            {
                PlcWriteResult missing = new PlcWriteResult();
                missing.Success = false;
                missing.ErrorMessage = "未找到 PLC 配置：" + name;
                return missing;
            }

            return await client.WriteDbAsync(dbNumber, startByte, data, cancellationToken);
        }

        /// <summary>取一台 PLC 的实时快照（后台采集，内存读取，不访问 S7）</summary>
        /// <param name="plccode">设备编码</param>
        public PlcSnapshot? GetSnapshot(string plccode)
        {
            PlcSnapshot? snapshot;
            bool found = _snapshots.TryGetValue(plccode, out snapshot);
            if (found == false)
            {
                return null;
            }

            return snapshot;
        }

        /// <summary>取全部 PLC 的实时快照（按配置顺序）</summary>
        public IReadOnlyList<PlcSnapshot> GetSnapshots()
        {
            List<PlcSnapshot> list = new List<PlcSnapshot>(_names.Count);
            foreach (string name in _names)
            {
                PlcSnapshot? snapshot = GetSnapshot(name);
                if (snapshot != null)
                {
                    list.Add(snapshot);
                }
            }

            return list;
        }

        /// <summary>
        /// 指定设备的一轮维护，由每设备独立后台循环调用，不扫其他设备。
        /// 未连接先等待重连；心跳失败即停止本设备后续采集/发送，不消耗其他设备的队列。
        /// </summary>
        public async Task MaintainDeviceAsync(string name, bool reconnect, bool poll, bool send,
            int heartbeatTimeoutMs, int batchSize, CancellationToken token)
        {
            S7PlcClient client = _clients[name];
            if (reconnect && client.IsConnected == false)
                await ConnectAsync(name, token);
            SetConnected(name, client.IsConnected);
            if (client.IsConnected == false)
                return;
            bool destacker = string.Equals(client.Config.DeviceType, "Destacker", StringComparison.OrdinalIgnoreCase);
            if (destacker)
            {
                await client.CheckHeartbeatAsync(heartbeatTimeoutMs, token);
                SetConnected(name, client.IsConnected);
                if (client.IsConnected == false)
                    return;
                if (poll)
                    await PollOneAsync(client, token);
            }
            if (send) await ProcessDeviceSendQueueAsync(name, batchSize, token);
        }

        private async Task ProcessDeviceSendQueueAsync(string deviceName, int batchSize, CancellationToken cancellationToken)
        {
            // 每设备队列独立数据库连接，不共享其他设备的活动读取器。
            using ISqlSugarClient db = _db.CopyNew();
            if (batchSize < 1) batchSize = 1;
            int pending = (int)PlcSendMsgStatus.Pending;
            int failed = (int)PlcSendMsgStatus.Failed;

            List<PlcSendMsg> messages = await db.Queryable<PlcSendMsg>()
                .Where(x => x.plccode == deviceName && (x.status == pending || x.status == failed))
                .OrderBy(x => x.createtime).Take(batchSize).ToListAsync();

            foreach (PlcSendMsg msg in messages)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                await SendOneAsync(db, msg, cancellationToken);
            }
        }

        /// <summary>
        /// 写入一条「整块字节数组」发送缓存（先落库再发送），返回主键。
        /// 业务下发请用 <see cref="EnqueueSignal"/>；本方法保留原始字节发送能力；新拆垛业务按新版点位下发。
        /// </summary>
        public long Enqueue(string plccode, int dbnumber, int startbyte, byte[] payload,
            string? businesstype = null, string? businessid = null)
        {
            if (string.IsNullOrWhiteSpace(plccode))
            {
                throw new ArgumentException("plccode 不能为空", nameof(plccode));
            }

            if (dbnumber <= 0)
            {
                throw new ArgumentException("dbnumber 必须大于 0", nameof(dbnumber));
            }

            if (startbyte < 0)
            {
                throw new ArgumentException("startbyte 不能小于 0", nameof(startbyte));
            }

            if (payload == null || payload.Length == 0)
            {
                throw new ArgumentException("payload 不能为空", nameof(payload));
            }

            DateTime now = DateTime.Now;
            PlcSendMsg msg = NewSendMsg(plccode, businesstype, businessid, now);
            msg.sendmode = PlcSendMsgMode.Bytes;
            msg.dbnumber = dbnumber;
            msg.startbyte = startbyte;
            msg.payload = HexCodec.ToHex(payload);

            return _db.Insertable(msg).ExecuteReturnBigIdentity();
        }

        /// <summary>
        /// 按点位入队（业务下发默认）：只落「工位号 + 信号名 + 值」，
        /// 后台 <see cref="SendOneAsync"/> 按代码点位定位偏移并按位写入。
        /// </summary>
        public long EnqueueSignal(string plccode, int stationno, string signalname, string value,
            string? businesstype = null, string? businessid = null, int dbNumber = 0)
        {
            if (string.IsNullOrWhiteSpace(plccode))
            {
                throw new ArgumentException("plccode 不能为空", nameof(plccode));
            }

            if (stationno < 0)
            {
                throw new ArgumentException("stationno 不能小于 0；无工位信号使用 0", nameof(stationno));
            }

            if (string.IsNullOrWhiteSpace(signalname))
            {
                throw new ArgumentException("signalname 不能为空", nameof(signalname));
            }

            DateTime now = DateTime.Now;
            PlcSendMsg msg = NewSendMsg(plccode, businesstype, businessid, now);
            msg.sendmode = PlcSendMsgMode.Signal;
            msg.stationno = stationno;
            msg.signalname = signalname;
            msg.signalvalue = value ?? "";

            // 冗余存一份定位信息，方便排查队列记录 & 下发时按 DB 号消歧（同名同工位信号）
            SignalPoint? point = FindPoint(plccode, stationno, signalname, dbNumber);
            if (point != null)
            {
                msg.dbnumber = point.DbNumber;
                msg.startbyte = point.ByteOffset;
            }
            else
            {
                msg.dbnumber = dbNumber;
            }

            return _db.Insertable(msg).ExecuteReturnBigIdentity();
        }

        /// <summary>构造一条待发送记录的公共字段。</summary>
        private static PlcSendMsg NewSendMsg(string plccode, string? businesstype, string? businessid, DateTime now)
        {
            PlcSendMsg msg = new PlcSendMsg();
            msg.plccode = plccode;
            msg.businesstype = businesstype ?? "";
            msg.businessid = businessid ?? "";
            msg.status = (int)PlcSendMsgStatus.Pending;
            msg.retrycount = 0;
            msg.maxretry = 3;
            msg.lasterror = "";
            msg.createtime = now;
            msg.sendtime = null;
            msg.updatetime = now;
            return msg;
        }

        /// <summary>重试尚未成功的记录，恢复待发送状态。</summary>
        /// <param name="id">缓存记录主键</param>
        public bool RetrySendMsg(long id)
        {
            DateTime now = DateTime.Now;
            return _db.Updateable<PlcSendMsg>()
                .SetColumns(msg => msg.status == (int)PlcSendMsgStatus.Pending)
                .SetColumns(msg => msg.retrycount == 0)
                .SetColumns(msg => msg.lasterror == "")
                .SetColumns(msg => msg.updatetime == now)
                .Where(msg => msg.id == id && msg.status != (int)PlcSendMsgStatus.Sent)
                .ExecuteCommand() > 0;
        }

        public long? ResendSentMsg(long id)
        {
            PlcSendMsg? original = _db.Queryable<PlcSendMsg>().InSingle(id);
            if (original == null) return null;
            if (original.status != (int)PlcSendMsgStatus.Sent)
                throw new InvalidOperationException("该记录尚未发送成功，请使用重新发送");

            if (original.sendmode == PlcSendMsgMode.Signal)
            {
                SignalPoint? point = FindPoint(original.plccode, original.stationno, original.signalname, original.dbnumber);
                if (point == null || (original.dbnumber > 0 && point.DbNumber != original.dbnumber))
                    throw new InvalidOperationException("当前点位表找不到原记录指定的信号和 DB 块");

                return EnqueueSignal(original.plccode, original.stationno, original.signalname, original.signalvalue,
                    original.businesstype, original.businessid, point.DbNumber);
            }

            return Enqueue(original.plccode, original.dbnumber, original.startbyte, HexCodec.FromHex(original.payload),
                original.businesstype, original.businessid);
        }

        /// <summary>
        /// 采集单台 PLC 一轮：先更新连接状态，再按点位配置逐点读 DB600/DB500，
        /// 把点位字节回填成整块缓冲区后交给原 codec 解析成强类型模型。
        /// 纸箱尺寸已包含在拆垛位点位内，不再额外读取旧版纸箱数组。
        /// 对外快照与任务调度完全不变，但 S7 报文按新版点位地址和长度读取。
        /// 点位表还没就绪时回退到原来的整块读，保证采集不会整体失效。
        /// </summary>
        /// <param name="client">设备客户端</param>
        /// <param name="cancellationToken">取消令牌</param>
        private async Task PollOneAsync(S7PlcClient client, CancellationToken cancellationToken)
        {
            string name = client.Config.Name;
            SetConnected(name, client.IsConnected);

            IReadOnlyList<SignalPoint> points = GetSignalPoints(name);
            if (points.Count == 0)
            {
                await PollOneWholeBlockAsync(client, cancellationToken);
                return;
            }

            int readDbNumber = client.Config.ReadDbNumber;
            BlockReadResult db600 = await ReadBlockByPointsAsync(client, readDbNumber,
                PLCDb600Codec.Length, "DB600", points, cancellationToken);
            if (db600.Success && db600.Buffer != null)
            {
                DestackerDb600 model = PLCDb600Codec.Parse(db600.Buffer, client.Config.DeviceNo);
                bool stationViewOk = await SaveStationViewsAsync(client.Config, model, cancellationToken);
                SetDb600(name, model, true, "", stationViewOk);
                LogPollRecovered(name, "DB600");
            }
            else
            {
                string error = db600.Error;
                SetDb600(name, null, false, error);
                LogPollError(name, "DB600", error);
            }

            int writeDbNumber = client.Config.WriteDbNumber;
            BlockReadResult db500 = await ReadBlockByPointsAsync(client, writeDbNumber,
                PLCDb500Codec.Length, "DB500", points, cancellationToken);
            if (db500.Success && db500.Buffer != null)
            {
                DestackerDb500 model = PLCDb500Codec.Parse(db500.Buffer);
                SetDb500(name, model, true, "");
                LogPollRecovered(name, "DB500");
            }
            else
            {
                string error = db500.Error;
                SetDb500(name, null, false, error);
                LogPollError(name, "DB500", error);
            }
        }

        /// <summary>回退路径：点位配置未就绪时按原来的方式整块读 DB600/DB500。</summary>
        private async Task PollOneWholeBlockAsync(S7PlcClient client, CancellationToken cancellationToken)
        {
            string name = client.Config.Name;

            int readDbNumber = client.Config.ReadDbNumber;
            PlcReadResult db600 = await client.ReadDbAsync(readDbNumber, 0, PLCDb600Codec.Length, cancellationToken, false);
            if (db600.Success && db600.Data != null)
            {
                DestackerDb600 model = PLCDb600Codec.Parse(db600.Data, client.Config.DeviceNo);
                bool stationViewOk = await SaveStationViewsAsync(client.Config, model, cancellationToken);
                SetDb600(name, model, true, "", stationViewOk);
                LogPollRecovered(name, "DB600");
            }
            else
            {
                string error = db600.ErrorMessage ?? "读取失败";
                SetDb600(name, null, false, error);
                LogPollError(name, "DB600", error);
            }

            int writeDbNumber = client.Config.WriteDbNumber;
            PlcReadResult db500 = await client.ReadDbAsync(writeDbNumber, 0, PLCDb500Codec.Length, cancellationToken, false);
            if (db500.Success && db500.Data != null)
            {
                DestackerDb500 model = PLCDb500Codec.Parse(db500.Data);
                SetDb500(name, model, true, "");
                LogPollRecovered(name, "DB500");
            }
            else
            {
                string error = db500.ErrorMessage ?? "读取失败";
                SetDb500(name, null, false, error);
                LogPollError(name, "DB500", error);
            }
        }

        /// <summary>DB600 读取成功后同步本组工位。空托盘号清掉数据库里上一盘的号码。</summary>
        private async Task<bool> SaveStationViewsAsync(PlcConfig config, DestackerDb600 model, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using ISqlSugarClient db = _db.CopyNew();
                Dictionary<string, string> pallets = new Dictionary<string, string>();
                foreach (KeyValuePair<int, string> station in model.StationPalletNos)
                {
                    // PLC4 使用相同 DB 布局，只有 67xx 对应现场工位。
                    if (config.DeviceNo == 4 && station.Key / 100 != 67) continue;
                    pallets.Add(station.Key.ToString(), station.Value);
                }

                string[] stationNos = pallets.Keys.ToArray();
                List<StationView> rows = await db.Queryable<StationView>()
                    .Where(row => stationNos.Contains(row.StationNo)).ToListAsync();
                Dictionary<string, StationView> existing = rows.ToDictionary(row => row.StationNo);
                List<StationView> inserts = new List<StationView>();
                List<StationView> updates = new List<StationView>();
                DateTime now = DateTime.Now;
                foreach (KeyValuePair<string, string> station in pallets)
                {
                    string stationNo = station.Key;
                    string palletNo = station.Value;
                    string state = palletNo.Length == 0 ? "空闲" : "占用";
                    if (!existing.TryGetValue(stationNo, out StationView? row))
                    {
                        row = new StationView { StationNo = stationNo, StationName = GetStationName(int.Parse(stationNo) % 100) };
                        inserts.Add(row);
                    }
                    else
                    {
                        if (row.StationInfo == palletNo && row.StationType == state)
                            continue;
                        updates.Add(row);
                    }
                    row.StationInfo = palletNo;
                    row.StationType = state;
                    row.UpdateTime = now;
                }

                if (inserts.Count > 0) await db.Insertable(inserts).ExecuteCommandAsync();
                if (updates.Count > 0)
                {
                    await db.Updateable(updates)
                        .UpdateColumns(row => new { row.StationInfo, row.StationType, row.UpdateTime })
                        .ExecuteCommandAsync();
                }
                LogPollRecovered(config.Name, "StationView", "同步");
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 下轮按最新采集值重试。本次写库失败不改变 PLC 通信状态。
                LogPollError(config.Name, "StationView", ex.Message, "同步");
                return false;
            }
        }

        private static string GetStationName(int suffix)
        {
            switch (suffix)
            {
                case 1: return "拣选口";
                case 2:
                case 3: return "出库口";
                case 5: return "左侧拆垛位";
                case 6: return "右侧拆垛位";
                case 7: return "田字形叠盘机";
                case 8: return "川字形叠盘机";
                default: return "工位";
            }
        }

        /// <summary>
        /// 按点位读一整块：把该 DB 下所有点位按 (起始字节, 长度) 去重合并成读请求，
        /// 逐条只读取该点位占用的字节，回填到整块缓冲区，再交给原 codec 解析。
        /// 例如同字节的 6 个 bool 合并成一次 1 字节读，避免报文数无谓膨胀。
        /// </summary>
        private static async Task<BlockReadResult> ReadBlockByPointsAsync(S7PlcClient client, int dbNumber,
            int blockLength, string blockName, IReadOnlyList<SignalPoint> points, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[blockLength];

            Dictionary<string, SignalPoint> plan = new Dictionary<string, SignalPoint>(StringComparer.Ordinal);
            foreach (SignalPoint point in points)
            {
                if (point.DbNumber != dbNumber)
                {
                    continue;
                }

                if (point.Length <= 0 || point.ByteOffset < 0 || point.ByteOffset + point.Length > blockLength)
                {
                    continue;
                }

                string key = point.ByteOffset + ":" + point.Length;
                if (!plan.ContainsKey(key))
                {
                    plan[key] = point;
                }
            }

            if (plan.Count == 0)
            {
                return new BlockReadResult { Error = blockName + " 无有效点位配置" };
            }

            foreach (SignalPoint point in plan.Values)
            {
                PlcReadResult read = await client.ReadDbAsync(dbNumber, point.ByteOffset, point.Length,
                    cancellationToken, false);
                if (!read.Success || read.Data == null)
                {
                    return new BlockReadResult { Error = read.ErrorMessage ?? "读取失败" };
                }

                int copyLength = Math.Min(read.Data.Length, point.Length);
                Array.Copy(read.Data, 0, buffer, point.ByteOffset, copyLength);
            }

            return new BlockReadResult { Success = true, Buffer = buffer };
        }

        /// <summary>按点位读取一块 DB 的结果。</summary>
        private sealed class BlockReadResult
        {
            // 回填后的整块缓冲区（可直接交给 codec 解析）
            public byte[]? Buffer { get; set; }

            // 是否成功
            public bool Success { get; set; }

            // 失败原因
            public string Error { get; set; } = "";
        }

        /// <summary>
        /// 发送单条缓存：成功置已发送，失败按次数重试或放弃。
        /// 按 sendmode 分流：Signal = 查点位表定位后按位写；Bytes = 原始字节数组写（兼容历史调用）。
        /// </summary>
        /// <param name="msg">缓存记录</param>
        /// <param name="cancellationToken">取消令牌</param>
        private async Task SendOneAsync(ISqlSugarClient db, PlcSendMsg msg, CancellationToken cancellationToken)
        {
            S7PlcClient? client;
            if (_clients.TryGetValue(msg.plccode, out client) == false)
            {
                MarkSendFailed(db, msg, "未找到 PLC 配置：" + msg.plccode);
                return;
            }

            string targetText;
            DateTime startTime = DateTime.Now;
            bool success = false;
            string errorMessage = "";

            try
            {
                if (msg.sendmode == PlcSendMsgMode.Signal)
                {
                    // 按点位下发：用工位号 + 信号名实时查点位表定位，配置改了不用重发旧记录
                    SignalPoint? point = FindPoint(msg.plccode, msg.stationno, msg.signalname, msg.dbnumber);
                    if (point == null)
                    {
                        targetText = $"{msg.plccode}/{msg.stationno}/{msg.signalname}";
                        MarkSendFailed(db, msg, "未找到点位配置：" + targetText);
                        return;
                    }

                    targetText = $"{msg.plccode}/{msg.stationno}/{msg.signalname} " +
                                 $"DB{point.DbNumber}@{point.Offset} = {msg.signalvalue}";
                    PlcWriteResult result = await WritePointValueAsync(client, point, msg.signalvalue, cancellationToken);
                    success = result.Success;
                    errorMessage = result.ErrorMessage;
                }
                else
                {
                    // 原始字节数组：按记录的 DB 和偏移发送，不用于新版拆垛业务
                    byte[] payload = HexCodec.FromHex(msg.payload);
                    targetText = "DB" + msg.dbnumber + "@" + msg.startbyte + " " + msg.payload;
                    PlcWriteResult result = await client.WriteDbAsync(msg.dbnumber, msg.startbyte, payload, cancellationToken);
                    success = result.Success;
                    errorMessage = result.ErrorMessage;
                }
            }
            catch (FormatException ex)
            {
                targetText = "DB" + msg.dbnumber + "@" + msg.startbyte;
                errorMessage = "缓存报文 hex 非法：" + ex.Message;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                targetText = "DB" + msg.dbnumber + "@" + msg.startbyte;
                errorMessage = ex.Message;
            }

            long elapsedMs = (long)(DateTime.Now - startTime).TotalMilliseconds;

            if (success)
            {
                msg.status = (int)PlcSendMsgStatus.Sent;
                msg.sendtime = DateTime.Now;
                msg.lasterror = "";
                msg.updatetime = DateTime.Now;
                db.Updateable(msg).ExecuteCommand();

                _logService.WritePlc(LogRiskLevel.Low, "PLC/" + msg.plccode, "SendMsg",
                    "发送缓存下发成功",
                    detail: targetText,
                    target: msg.plccode, success: true, elapsedMs: elapsedMs, ipAddress: client.Config.Ip);
                return;
            }

            MarkSendFailed(db, msg, errorMessage, elapsedMs, client.Config.Ip);
        }

        /// <summary>
        /// 按点位写入的核心实现：只按 point.ByteOffset + point.Length 写。
        /// bool 会先读回同字节再改位，绝不清掉同一字节里其它 7 个信号。
        /// </summary>
        private static async Task<PlcWriteResult> WritePointValueAsync(S7PlcClient client, SignalPoint point,
            string value, CancellationToken cancellationToken)
        {
            byte[]? currentByte = null;
            if (point.DataType.Equals("bool", StringComparison.OrdinalIgnoreCase))
            {
                PlcReadResult current = await client.ReadDbAsync(point.DbNumber, point.ByteOffset, 1,
                    cancellationToken, false);
                if (!current.Success || current.Data == null)
                {
                    return new PlcWriteResult
                    {
                        Success = false,
                        ErrorMessage = "写 bool 前读回同字节失败：" + (current.ErrorMessage ?? "读取失败")
                    };
                }

                currentByte = current.Data;
            }

            byte[] data;
            try
            {
                data = SignalPointCodec.Encode(point, value, currentByte);
            }
            catch (Exception ex)
            {
                return new PlcWriteResult { Success = false, ErrorMessage = "写入值格式不合法：" + ex.Message };
            }

            return await client.WriteDbAsync(point.DbNumber, point.ByteOffset, data, cancellationToken);
        }

        /// <summary>生成本条发送缓存的可读描述：按点位记录显示工位号/信号名/值，字节数组记录显示 DB@偏移+hex。</summary>
        private static string DescribeSendMsg(PlcSendMsg msg)
        {
            if (msg.sendmode == PlcSendMsgMode.Signal)
            {
                string db = msg.dbnumber > 0 ? " DB" + msg.dbnumber + "@" + msg.startbyte : "";
                return $"{msg.plccode}/{msg.stationno}/{msg.signalname} = {msg.signalvalue}{db}";
            }

            return "DB" + msg.dbnumber + "@" + msg.startbyte + " " + msg.payload;
        }

        /// <summary>发送失败处理：重试次数 +1，未到上限置待重试，到上限置已放弃并记高风险日志。</summary>
        /// <param name="msg">缓存记录</param>
        /// <param name="errorMessage">失败原因</param>
        /// <param name="elapsedMs">本次耗时</param>
        /// <param name="ipAddress">设备 IP</param>
        private void MarkSendFailed(ISqlSugarClient db, PlcSendMsg msg, string errorMessage, long elapsedMs = 0, string ipAddress = "")
        {
            msg.retrycount = msg.retrycount + 1;
            msg.lasterror = errorMessage;
            msg.updatetime = DateTime.Now;

            if (msg.retrycount >= msg.maxretry)
            {
                msg.status = (int)PlcSendMsgStatus.Abandoned;
            }
            else
            {
                msg.status = (int)PlcSendMsgStatus.Failed;
            }

            db.Updateable(msg).ExecuteCommand();

            string detail = DescribeSendMsg(msg) + "；原因：" + errorMessage;
            if (msg.status == (int)PlcSendMsgStatus.Abandoned)
            {
                _logService.WritePlc(LogRiskLevel.High, "PLC/" + msg.plccode, "SendMsg",
                    "发送缓存重试达到上限，已放弃（需人工处理）",
                    detail: detail,
                    target: msg.plccode, success: false, elapsedMs: elapsedMs, ipAddress: ipAddress);
                return;
            }

            _logService.WritePlc(LogRiskLevel.Medium, "PLC/" + msg.plccode, "SendMsg",
                "发送缓存下发失败，等待重试（第 " + msg.retrycount + " 次）",
                detail: detail,
                target: msg.plccode, success: false, elapsedMs: elapsedMs, ipAddress: ipAddress);
        }

        /// <summary>把设备客户端转成对外展示的状态对象。</summary>
        /// <param name="client">设备客户端</param>
        private static PlcStatus ToStatus(S7PlcClient client)
        {
            PlcConfig config = client.Config;
            PlcStatus status = new PlcStatus();
            status.Name = config.Name;
            status.DisplayName = config.DisplayName;
            status.DeviceType = config.DeviceType;
            status.DeviceNo = config.DeviceNo;
            status.Ip = config.Ip;
            status.Protocol = config.Protocol;
            status.Port = config.Port;
            status.CpuType = config.CpuType;
            status.Rack = config.Rack;
            status.Slot = config.Slot;
            status.ReadDbNumber = config.ReadDbNumber;
            status.WriteDbNumber = config.WriteDbNumber;
            status.Rgv = string.Equals(config.DeviceType, "RGV", StringComparison.OrdinalIgnoreCase) ? config.Rgv : null;
            status.IsConnected = client.IsConnected;
            status.LastError = client.LastError;
            status.LastCommunicationError = client.LastCommunicationError;
            status.LastPingResult = client.LastPingResult;
            status.LastConnectTime = client.LastConnectTime;
            status.HeartbeatValue = client.HeartbeatValue;
            status.HeartbeatHealthy = client.HeartbeatHealthy;
            status.HeartbeatError = client.HeartbeatError;
            status.LastHeartbeatChangeTime = client.LastHeartbeatChangeTime;
            return status;
        }

        /// <summary>更新快照的连接状态。</summary>
        /// <param name="plccode">设备编码</param>
        /// <param name="connected">是否已连接</param>
        private void SetConnected(string plccode, bool connected)
        {
            PlcSnapshot snapshot = GetOrCreateSnapshot(plccode);
            snapshot.Connected = connected;
            if (!connected)
            {
                snapshot.StationViewOk = false;
            }
        }

        /// <summary>更新 DB600 快照：复制出新的快照对象后整体替换。</summary>
        /// <param name="plccode">设备编码</param>
        /// <param name="data">解析后的对象，读取失败传 null</param>
        /// <param name="ok">是否读取成功</param>
        /// <param name="error">失败说明</param>
        /// <param name="stationViewOk">当前采集的工位数据是否已落库</param>
        private void SetDb600(string plccode, DestackerDb600? data, bool ok, string error, bool stationViewOk = false)
        {
            PlcSnapshot current = GetOrCreateSnapshot(plccode);
            PlcSnapshot next = CopySnapshot(current);
            next.Version = current.Version + 1;
            next.UpdatedAt = DateTime.Now;
            next.Db600 = data;
            next.Db600Ok = ok;
            next.StationViewOk = stationViewOk;
            next.Db600Error = error;
            if (ok)
            {
                next.Db600Time = next.UpdatedAt;
            }
            else
            {
                next.Db600Time = current.Db600Time;
            }

            _snapshots[plccode] = next;
        }

        /// <summary>更新 DB500 快照：同样整体替换。</summary>
        /// <param name="plccode">设备编码</param>
        /// <param name="data">解析后的对象，读取失败传 null</param>
        /// <param name="ok">是否读取成功</param>
        /// <param name="error">失败说明</param>
        private void SetDb500(string plccode, DestackerDb500? data, bool ok, string error)
        {
            PlcSnapshot current = GetOrCreateSnapshot(plccode);
            PlcSnapshot next = CopySnapshot(current);
            next.Version = current.Version + 1;
            next.UpdatedAt = DateTime.Now;
            next.Db500 = data;
            next.Db500Ok = ok;
            next.Db500Error = error;
            if (ok)
            {
                next.Db500Time = next.UpdatedAt;
            }
            else
            {
                next.Db500Time = current.Db500Time;
            }

            _snapshots[plccode] = next;
        }

        /// <summary>取快照；首次访问时创建空快照。</summary>
        /// <param name="plccode">设备编码</param>
        private PlcSnapshot GetOrCreateSnapshot(string plccode)
        {
            PlcSnapshot? existing;
            bool found = _snapshots.TryGetValue(plccode, out existing);
            if (found && existing != null)
            {
                return existing;
            }

            PlcSnapshot created = new PlcSnapshot();
            created.Plccode = plccode;
            created.UpdatedAt = DateTime.Now;
            _snapshots[plccode] = created;
            return created;
        }

        /// <summary>复制一份快照（只复制引用字段，DB600/DB500 对象本身只读使用）。</summary>
        /// <param name="current">当前快照</param>
        private static PlcSnapshot CopySnapshot(PlcSnapshot current)
        {
            PlcSnapshot next = new PlcSnapshot();
            next.Plccode = current.Plccode;
            next.Connected = current.Connected;
            next.Version = current.Version;
            next.UpdatedAt = current.UpdatedAt;
            next.Db600 = current.Db600;
            next.Db600Time = current.Db600Time;
            next.Db600Ok = current.Db600Ok;
            next.StationViewOk = current.StationViewOk;
            next.Db600Error = current.Db600Error;
            next.Db500 = current.Db500;
            next.Db500Time = current.Db500Time;
            next.Db500Ok = current.Db500Ok;
            next.Db500Error = current.Db500Error;
            return next;
        }

        /// <summary>读取失败：同一块数据失败原因没变就不重复记，避免断线期间刷日志。</summary>
        /// <param name="plccode">设备编码</param>
        /// <param name="block">数据块名，如 DB600</param>
        /// <param name="error">失败原因</param>
        /// <param name="operation">日志中的操作名称</param>
        private void LogPollError(string plccode, string block, string error, string operation = "读取")
        {
            string key = plccode + "|" + block;
            lock (_pollLogLock)
            {
                string? lastError;
                bool exists = _lastPollErrors.TryGetValue(key, out lastError);
                if (exists && lastError != null && string.Equals(lastError, error, StringComparison.Ordinal))
                {
                    return;
                }

                _lastPollErrors[key] = error;
            }

            _logService.WritePlc(LogRiskLevel.Medium, "PLC/" + plccode, "PollError",
                block + " " + operation + "失败：" + error, target: plccode, success: false);
        }

        /// <summary>读取恢复：之前有失败才记一条，正常期间不写日志。</summary>
        /// <param name="plccode">设备编码</param>
        /// <param name="block">数据块名，如 DB600</param>
        /// <param name="operation">日志中的操作名称</param>
        private void LogPollRecovered(string plccode, string block, string operation = "读取")
        {
            string key = plccode + "|" + block;
            bool hadError;
            lock (_pollLogLock)
            {
                hadError = _lastPollErrors.Remove(key);
            }

            if (hadError == false)
            {
                return;
            }

            _logService.WritePlc(LogRiskLevel.Low, "PLC/" + plccode, "PollRecovered",
                block + " " + operation + "恢复正常", target: plccode, success: true);
        }

        /// <summary>点位只取代码中的版本定义，设备配置用于关联 PLC 编码、IP 和 DB 号。</summary>
        public IReadOnlyList<SignalPoint> GetSignalPoints(string? plccode = null)
        {
            List<SignalPoint> result = new();
            foreach (PlcConfig config in GetConfigs())
            {
                if (!string.Equals(config.DeviceType, "Destacker", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(plccode) && !string.Equals(config.Name, plccode, StringComparison.OrdinalIgnoreCase)) continue;

                IReadOnlyList<SignalDef> points = PlcSignalDefinitions.BasePoints;
                for (int i = 0; i < points.Count; i++)
                {
                    SignalDef point = points[i];
                    int station = point.StationNo == 0 ? 0 : point.StationNo + (config.DeviceNo - 1) * 200;
                    if (config.DeviceNo == 4 && station >= 6800) continue;
                    result.Add(new SignalPoint
                    {
                        Id = config.DeviceNo * 1000 + i + 1,
                        Plccode = config.Name,
                        PlcIp = config.Ip ?? "",
                        StationNo = station,
                        SignalName = point.SignalName,
                        DataType = point.DataType,
                        Offset = point.Offset,
                        ByteOffset = point.ByteOffset,
                        Bit = point.Bit,
                        Length = point.Length,
                        DbNumber = point.DbNumber == 500 ? config.WriteDbNumber : config.ReadDbNumber
                    });
                }
            }
            return result;
        }

        private SignalPoint? FindPoint(string plccode, int stationNo, string signalName, int dbNumber = 0)
        {
            SignalPoint? fallback = null;
            foreach (SignalPoint point in GetSignalPoints(plccode))
            {
                if (point.StationNo != stationNo
                    || !string.Equals(point.SignalName, signalName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (dbNumber > 0)
                {
                    if (point.DbNumber == dbNumber)
                    {
                        return point;
                    }

                    fallback ??= point;
                    continue;
                }

                if (point.DbNumber == 500)
                {
                    return point;
                }

                fallback ??= point;
            }

            return fallback;
        }

        /// <summary>把点位元信息填进读取结果。</summary>
        private static void FillSignalMeta(SignalValue target, SignalPoint point)
        {
            target.Id = point.Id;
            target.Plccode = point.Plccode;
            target.StationNo = point.StationNo;
            target.SignalName = point.SignalName;
            target.DataType = point.DataType;
            target.DbNumber = point.DbNumber;
            target.Offset = point.Offset;
            target.Length = point.Length;
        }

        /// <summary>按工位号 + 信号名读取单个点位：只按偏移量+长度读，不整块读。</summary>
        public async Task<SignalValue> ReadSignalAsync(string plccode, int stationNo, string signalName,
            CancellationToken cancellationToken = default, int dbNumber = 0)
        {
            SignalValue value = new SignalValue
            {
                Plccode = plccode,
                StationNo = stationNo,
                SignalName = signalName
            };

            SignalPoint? point = FindPoint(plccode, stationNo, signalName, dbNumber);
            if (point == null)
            {
                value.ErrorMessage = $"未找到点位：{plccode}/{stationNo}/{signalName}";
                return value;
            }

            FillSignalMeta(value, point);

            if (!_clients.TryGetValue(plccode, out S7PlcClient? client))
            {
                value.ErrorMessage = "未找到 PLC 配置：" + plccode;
                return value;
            }

            PlcReadResult read = await client.ReadDbAsync(point.DbNumber, point.ByteOffset, point.Length,
                cancellationToken);
            if (!read.Success || read.Data == null)
            {
                value.ErrorMessage = read.ErrorMessage ?? "读取失败";
                return value;
            }

            try
            {
                value.Value = SignalPointCodec.Decode(point, read.Data);
                value.Success = true;
            }
            catch (Exception ex)
            {
                value.ErrorMessage = "点位值解码失败：" + ex.Message;
            }

            return value;
        }

        /// <summary>
        /// 按工位号 + 信号名写入单个点位：只按偏移量+长度写。
        /// bool 先读回同字节再改位，避免清掉同一字节里其它 7 个信号。
        /// </summary>
        public async Task<PlcWriteResult> WriteSignalAsync(string plccode, int stationNo, string signalName,
            string value, CancellationToken cancellationToken = default, int dbNumber = 0)
        {
            SignalPoint? point = FindPoint(plccode, stationNo, signalName, dbNumber);
            if (point == null)
            {
                return new PlcWriteResult
                {
                    Success = false,
                    ErrorMessage = $"未找到点位：{plccode}/{stationNo}/{signalName}"
                };
            }

            if (!_clients.TryGetValue(plccode, out S7PlcClient? client))
            {
                return new PlcWriteResult { Success = false, ErrorMessage = "未找到 PLC 配置：" + plccode };
            }

            return await WritePointValueAsync(client, point, value, cancellationToken);
        }

        /// <summary>
        /// 把完整 DB 块数据按点位配置切片后逐点位写入，不整块覆盖。
        /// 同字节的多个 bool 会自动合并成一次 1 字节读改写，不会互相清位；
        /// 代码定义完整 DB500 点位；此业务入口只写拆垛位和扫码信息。
        /// </summary>
        public async Task<PlcWriteResult> WriteDbByPointsAsync(string name, int dbNumber, byte[] data,
            CancellationToken cancellationToken = default)
        {
            if (!_clients.TryGetValue(name, out S7PlcClient? client))
            {
                return new PlcWriteResult { Success = false, ErrorMessage = "未找到 PLC 配置：" + name };
            }

            // 2026-12-04 起四台 PLC 使用同一套 DB500 点位，按点位切片写入。
            if (data == null)
            {
                return new PlcWriteResult { Success = false, ErrorMessage = "写入数据不能为空" };
            }

            IReadOnlyList<SignalPoint> points = GetSignalPoints(name);
            if (points.Count == 0)
            {
                return new PlcWriteResult { Success = false, ErrorMessage = "点位配置未就绪，拒绝整块写入" };
            }

            // 按 (起始字节, 长度) 去重：同字节的多个 bool 合并成一次写
            Dictionary<string, SignalPoint> plan = new Dictionary<string, SignalPoint>(StringComparer.Ordinal);
            List<SignalPoint> boolPoints = new List<SignalPoint>();
            foreach (SignalPoint point in points)
            {
                if (point.DbNumber != dbNumber || point.Length <= 0 || point.ByteOffset < 0
                    || point.ByteOffset + point.Length > data.Length)
                {
                    continue;
                }

                // DB500 只下发字节 2～201，跳过心跳回环、RGV 交互和垒盘区域。
                if (dbNumber == 500 && (point.ByteOffset < 2
                    || point.ByteOffset + point.Length > PLCDb500Codec.Length))
                {
                    continue;
                }

                if (point.DataType.Equals("bool", StringComparison.OrdinalIgnoreCase))
                {
                    boolPoints.Add(point);
                    continue;
                }

                plan[point.ByteOffset + ":" + point.Length] = point;
            }

            if (plan.Count == 0 && boolPoints.Count == 0)
            {
                return new PlcWriteResult { Success = false, ErrorMessage = "DB" + dbNumber + " 无有效点位配置" };
            }

            // 按地址升序写入，保证每组收到标志位排在该组业务数据之后。
            List<SignalPoint> writePoints = new List<SignalPoint>(plan.Values);
            writePoints.Sort((left, right) => left.ByteOffset.CompareTo(right.ByteOffset));

            // 非 bool 点位：直接从编码缓冲区切片写入。
            foreach (SignalPoint point in writePoints)
            {
                byte[] slice = new byte[point.Length];
                Array.Copy(data, point.ByteOffset, slice, 0, point.Length);
                PlcWriteResult result = await client.WriteDbAsync(dbNumber, point.ByteOffset, slice,
                    cancellationToken);
                if (!result.Success)
                {
                    return new PlcWriteResult
                    {
                        Success = false,
                        ErrorMessage = $"点位 {point.SignalName}@{point.Offset} 写入失败：{result.ErrorMessage}"
                    };
                }
            }

            // bool 点位：按字节分组，先读回同字节、按目标数据改好所有位、再整字节写回
            Dictionary<int, List<SignalPoint>> byByte = new Dictionary<int, List<SignalPoint>>();
            foreach (SignalPoint point in boolPoints)
            {
                if (!byByte.TryGetValue(point.ByteOffset, out List<SignalPoint>? list))
                {
                    list = new List<SignalPoint>();
                    byByte[point.ByteOffset] = list;
                }

                list.Add(point);
            }

            foreach (KeyValuePair<int, List<SignalPoint>> entry in byByte)
            {
                int offset = entry.Key;
                PlcReadResult current = await client.ReadDbAsync(dbNumber, offset, 1, cancellationToken, false);
                if (!current.Success || current.Data == null)
                {
                    return new PlcWriteResult
                    {
                        Success = false,
                        ErrorMessage = $"DB{dbNumber}@{offset} 读回同字节失败：{current.ErrorMessage}"
                    };
                }

                byte[] merged = new byte[1] { current.Data[0] };
                byte target = data[offset];
                foreach (SignalPoint point in entry.Value)
                {
                    bool flag = (target & (1 << point.Bit)) != 0;
                    S7Codec.WriteBool(merged, 0, point.Bit, flag);
                }

                PlcWriteResult result = await client.WriteDbAsync(dbNumber, offset, merged, cancellationToken);
                if (!result.Success)
                {
                    return new PlcWriteResult
                    {
                        Success = false,
                        ErrorMessage = $"DB{dbNumber}@{offset} 位写入失败：{result.ErrorMessage}"
                    };
                }
            }

            return new PlcWriteResult { Success = true };
        }

    }
}
