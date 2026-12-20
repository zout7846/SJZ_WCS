using System.Diagnostics;
using System.ComponentModel;
using System.Net.NetworkInformation;
using Interface.Logs;
using Interface.PLC;
using Model.Logs;
using Model.PLC;
using S7.Net;

namespace Service.PLC
{
    /// <summary>
    /// 管理一台设备的 S7 会话：连接、断开、DB 读写和拆垛 PLC 心跳回环。
    /// PlcService 为每台设备创建一个实例，连接参数来自数据库 PLCinfo 或 RGVinfo。
    /// 本类不创建后台循环；PlcBackgroundService 经 PlcService 定时调用连接和心跳方法。
    /// Ping 检查网络，S7 握手建立会话，DB 心跳检查 PLC 程序是否仍在更新信号。
    /// 三者含义不同，不能仅凭 Ping 成功或 IsConnected=true 判断心跳正常。
    /// </summary>
    public class S7PlcClient
    {
        // 串行化访问 S7.Net 的 Plc 对象，避免多线程同时读写导致异常
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        // 统一的自定义日志入口，设备类型决定写入 PLC 分类还是 RGV 分类。
        private readonly ILogService _logService;
        // 单次通信的超时，来自 Config.Timeout；与“心跳多久不变算故障”是两个参数。
        private readonly TimeSpan _timeout;
        // 将数据库里的型号名称转换为 S7.Net 枚举，连接时直接使用。
        private readonly CpuType _cpuType;

        // 该设备的日志分类（按 DeviceType 区分 RGV / 拆垛 PLC）。
        private readonly LogCategory _logCategory;

        // 模块名前缀：RGV 设备显示 "RGV/RGV01"，输送线拆垛 PLC 显示 "PLC/PLC1"。
        private readonly string _modulePrefix;

        // 连接失败日志的抑制间隔：后台重连服务每 5 秒重试一次，失败日志按此间隔去重，避免刷屏
        private static readonly TimeSpan ConnectFailureLogInterval = TimeSpan.FromSeconds(30);

        // 自动重连时限制重复失败日志。
        private DateTime _lastConnectFailureLogAt = DateTime.MinValue;
        // 连接成功日志同样限流：链路抖动时重连会频繁成功。
        private DateTime _lastConnectSuccessLogAt = DateTime.MinValue;

        // 真实 S7 连接对象，首次连接成功前为 null
        private Plc? _plc;

        // 这台 PLC 的配置
        public PlcConfig Config { get; }

        /// <summary>设备编码，来自数据库配置。</summary>
        public string Name
        {
            get { return Config.Name; }
        }

        /// <summary>
        /// S7.Net 当前报告的会话状态；读取本属性不会发 Ping 或 DB 请求。
        /// 网络刚断开时，会话状态可能尚未更新，因此还需周期执行 DB 心跳检测。
        /// 心跳失败时会主动关闭会话，使本属性变为 false，供后台重连判断。
        /// </summary>
        public bool IsConnected
        {
            get
            {
                if (_plc == null)
                {
                    return false;
                }

                return _plc.IsConnected;
            }
        }

        /// <summary>最近的连接、断开或心跳故障；新连接成功或主动断开成功时清空。</summary>
        public string LastError { get; private set; } = "";

        /// <summary>最近的 DB 读写或心跳故障；普通 DB 读写成功时清空，连接成功不会清除历史读写错误。</summary>
        public string LastCommunicationError { get; private set; } = "";

        /// <summary>最近一次连接尝试中的 Ping 结果，连接后不会继续定时 Ping。</summary>
        public string LastPingResult { get; private set; } = "尚未检测";

        // 最近一次 S7 握手成功的本地时间。断开时保留，便于现场查看最后连接时间。
        public DateTime? LastConnectTime { get; private set; }

        // 是否已有当前会话的第一次心跳采样。初始 false 和“已读到低电平”必须区分。
        // PlcService 只对拆垛 PLC 调用心跳方法；RGV 协议没有定义这两个点，不能套用。
        private bool _hasHeartbeat;
        // 最近一次心跳变化的单调计时值，单位毫秒；首次采样时也设置，用作等待翻转的起点。
        // 不使用 DateTime 计算超时，避免电脑校时造成误判。
        private long _heartbeatChangedAt;
        /// <summary>最近一次成功读取并完成回环的心跳值；null 表示当前会话尚无有效采样。</summary>
        public bool? HeartbeatValue { get; private set; }
        /// <summary>当前会话已经观察到心跳翻转且回写成功；首次采样、断开、重连和故障时为 false。</summary>
        public bool HeartbeatHealthy { get; private set; }
        /// <summary>尚未检测、等待翻转或失败原因；确认心跳正常后为空字符串。</summary>
        public string HeartbeatError { get; private set; } = "尚未检测";
        /// <summary>最近一次观察到翻转的本地时间，仅用于展示；首次采样不算翻转，关闭会话时清空。</summary>
        public DateTime? LastHeartbeatChangeTime { get; private set; }

        /// <summary>保存数据库配置并检查通信参数；构造时不访问 PLC、不执行 Ping。</summary>
        /// <param name="config">当前设备配置，IP、型号、端口、机架、插槽、DB 号均由调用方从数据库加载。</param>
        /// <param name="logService">自定义日志服务，连接和读写结果统一通过它记录。</param>
        /// <exception cref="ArgumentException">超时、型号、协议或端口配置不合法，直接指出配置错误，不猜测替代值。</exception>
        public S7PlcClient(PlcConfig config, ILogService logService)
        {
            Config = config;
            _logService = logService;
            _logCategory = LogCategory.Plc;
            _modulePrefix = "PLC";
            if (string.Equals(config.DeviceType, "RGV", StringComparison.OrdinalIgnoreCase))
            {
                _logCategory = LogCategory.Rgv;
                _modulePrefix = "RGV";
            }
            if (config.Timeout <= 0)
            {
                throw new ArgumentException("PLC[" + config.Name + "] 的超时时间必须大于 0 毫秒");
            }
            _timeout = TimeSpan.FromMilliseconds(config.Timeout);

            if (Enum.TryParse(config.CpuType, true, out _cpuType) == false)
            {
                throw new ArgumentException(
                    $"PLC[{config.Name}] 的 CpuType 配置无效：{config.CpuType}（可选 S71200/S71500/S7300/S7400/S7200/S7200Smart）");
            }

            if (string.Equals(config.Protocol, "S7", StringComparison.OrdinalIgnoreCase) == false)
            {
                throw new ArgumentException(
                    $"PLC[{config.Name}] 的通讯协议配置无效：{config.Protocol}（当前仅支持 S7）");
            }

            if (config.Port <= 0 || config.Port > 65535)
            {
                throw new ArgumentException(
                    $"PLC[{config.Name}] 的端口配置无效：{config.Port}（S7 默认 102）");
            }
        }

        /// <summary>
        /// 连接入口：检查 IP → Ping → S7 握手。
        /// 不读取 DB500/DB600，也不发送业务数据；DB 是否存在由后续读写结果判断。
        /// 手动连接和后台重连共用本方法，一次调用只尝试连接一次。
        /// </summary>
        /// <param name="cancellationToken">HTTP 请求或应用停止的取消令牌；取消会向上抛出，不当作设备故障。</param>
        /// <returns>会话已存在或本次握手成功返回 true；失败返回 false，原因保存在 LastError。</returns>
        /// <remarks>返回 true 仅说明 S7 会话建立；后台还需调用 CheckHeartbeatAsync 确认心跳。</remarks>
        public async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
        {
            // 同一设备的连接、断开、读写共用一个锁，避免读写中途被替换连接。
            await _gate.WaitAsync(cancellationToken);
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                if (IsConnected)
                {
                    // 已建立会话时直接复用，不重新 Ping，也不清除已经确认的心跳状态。
                    return true;
                }

                // 丢弃上次失败的连接对象；新会话必须重新采样，不能沿用旧心跳正常标志。
                ResetPlcAfterFailure();
                LastPingResult = "尚未检测";
                if (string.IsNullOrWhiteSpace(Config.Ip))
                {
                    LastError = "未配置 IP 地址";
                    WriteConnectFailureLog(LastError, stopwatch.ElapsedMilliseconds);
                    return false;
                }

                // 先 Ping。超时或不可达时退出。本机拒绝 ICMP 探测时，由 S7 握手判断连接。
                if (await CanAttemptS7Async(cancellationToken) == false)
                {
                    LastError = LastPingResult;
                    WriteConnectFailureLog(LastError, stopwatch.ElapsedMilliseconds);
                    return false;
                }

                // 第二步：使用数据库中的型号、IP、端口、机架、插槽建立 S7 连接。
                _plc = new Plc(_cpuType, Config.Ip, Config.Port, (short)Config.Rack, (short)Config.Slot);
                _plc.ReadTimeout = Config.Timeout;
                _plc.WriteTimeout = Config.Timeout;
                using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    // 两种情况都能中止握手：调用方取消，或 Config.Timeout 时间内未完成。
                    // using 结束时释放计时器资源；不会关闭已经建立的 S7 会话。
                    timeout.CancelAfter(_timeout);
                    await _plc.OpenAsync(timeout.Token);
                }

                if (_plc.IsConnected == false)
                {
                    throw new InvalidOperationException("S7 握手结束，但连接未建立");
                }

                // 只有 S7 握手成功才返回成功。读写错误由 LastCommunicationError 单独保存。
                LastError = "";
                LastConnectTime = DateTime.Now;
                ResetHeartbeat();
                _lastConnectFailureLogAt = DateTime.MinValue;
                string detail = "IP=" + Config.Ip + "; 端口=" + Config.Port
                    + "; 型号=" + Config.CpuType + "; 机架/插槽=" + Config.Rack + "/" + Config.Slot
                    + "; Ping=" + LastPingResult;
                // 断线抖动时重连会反复成功，成功日志同样按 30 秒限流，避免把日志表刷满。
                DateTime now = DateTime.Now;
                if (now - _lastConnectSuccessLogAt >= ConnectFailureLogInterval)
                {
                    _lastConnectSuccessLogAt = now;
                    WriteDeviceLog(LogRiskLevel.Low, "Connect", "S7 连接成功", detail,
                        success: true, elapsedMs: stopwatch.ElapsedMilliseconds);
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                ResetPlcAfterFailure();
                // 调用方取消与设备超时分开处理，应用停止时不记录成 PLC 故障。
                if (cancellationToken.IsCancellationRequested)
                {
                    LastError = "连接已取消";
                    throw;
                }

                LastError = "S7 连接超时（" + Config.Timeout + " ms）";
                WriteConnectFailureLog(LastError, stopwatch.ElapsedMilliseconds);
                return false;
            }
            catch (Exception ex)
            {
                ResetPlcAfterFailure();
                LastError = "S7 连接失败：" + ex.GetBaseException().Message;
                WriteConnectFailureLog(LastError, stopwatch.ElapsedMilliseconds);
                return false;
            }
            finally
            {
                // 成功、失败、异常都要释放锁，否则后续重连和 DB 访问会一直等待。
                _gate.Release();
            }
        }

        /// <summary>
        /// 发一次 ICMP Ping，只判断 IP 是否可达，不检查 TCP 端口或 PLC 的 DB。
        /// 使用 Config.Timeout 限制等待时间，将结果保存到 LastPingResult 供接口展示。
        /// </summary>
        /// <param name="cancellationToken">调用方取消时向上抛出，由 ConnectAsync 统一清理连接。</param>
        /// <returns>目标响应或本机拒绝本次探测时尝试 S7 握手。</returns>
        private async Task<bool> CanAttemptS7Async(CancellationToken cancellationToken)
        {
            try
            {
                IPStatus status = await SendPingAsync(cancellationToken);
                if (status == IPStatus.Success)
                {
                    LastPingResult = "Ping 成功";
                    return true;
                }
                LastPingResult = "Ping 失败：" + status;
                return false;
            }
            catch (OperationCanceledException)
            {
                LastPingResult = "Ping 已取消";
                throw;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Exception reason = ex.GetBaseException();
                // Windows 拒绝 ICMP 调用时可能返回系统错误 5 或套接字错误 10013。
                if (reason is UnauthorizedAccessException ||
                    (reason is Win32Exception error && (error.NativeErrorCode == 5 || error.NativeErrorCode == 10013)))
                {
                    LastPingResult = "Ping 受限：" + reason.Message;
                    return true;
                }
                LastPingResult = "Ping 失败：" + reason.Message;
                return false;
            }
        }

        protected virtual async Task<IPStatus> SendPingAsync(CancellationToken token)
        {
            using (Ping ping = new Ping())
            {
                PingReply reply = await ping.SendPingAsync(Config.Ip, _timeout, cancellationToken: token);
                return reply.Status;
            }
        }

        /// <summary>
        /// 读取 DB600.DBX0.0，原值回写 DB500.DBX0.0。
        /// 第一次读取只建立基准；观察到翻转且回写成功后，才确认心跳正常。
        /// 超时或 DB 读写失败则关闭连接，让后台重新连接。
        /// </summary>
        /// <param name="unchangedTimeoutMs">心跳持续不变的最大时间，单位毫秒；从后台 HeartbeatTimeoutMs 配置传入。</param>
        /// <param name="cancellationToken">应用停止令牌；取消时关闭会话并向上抛出。</param>
        /// <remarks>
        /// 每次调用只完成一轮读取、回环和状态判断，不在方法内循环或延时。
        /// ReadDbNumber/WriteDbNumber 来自数据库；拆垛约定 DB600/DB500，偏移均为字节 0、位 0。
        /// PLC 负责翻转输入心跳，WCS 只原值回环，不能由 WCS 自己取反生成 PLC 心跳。
        /// </remarks>
        public async Task CheckHeartbeatAsync(int unchangedTimeoutMs, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                Plc? plc = _plc;
                if (plc == null || plc.IsConnected == false)
                {
                    // 这里只监测已有会话；连接由后台重连步骤或手动连接接口负责。
                    return;
                }

                using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(_timeout);
                    // S7 按字节读取，因此读取 1 字节后用 & 1 提取最低位，忽略其余七个位。
                    // 同一个 timeout 覆盖本轮“读取+回写”的总通信等待，不是分别等待两次超时。
                    byte[] data = await plc.ReadBytesAsync(DataType.DataBlock, Config.ReadDbNumber, 0, 1, timeout.Token);
                    bool value = (data[0] & 1) != 0;

                    // 原值回环：PLC 发 1 就写 1，发 0 就写 0；即使本轮没变化也回写。
                    // 使用 S7 按位写，不覆盖字节 0 的其他七个位，也不经过业务发送队列。
                    // 若此处失败，不更新后面的健康状态，直接进入故障处理。
                    await plc.WriteBitAsync(DataType.DataBlock, Config.WriteDbNumber, 0, 0, value, timeout.Token);

                    long now = Environment.TickCount64;
                    if (_hasHeartbeat == false)
                    {
                        // 第一次可能刚好读到 0 或 1，这只能证明 DB 可读，不能证明 PLC 正在翻转。
                        // 记录基准值并开始计时，等待后续采样观察到不同的值。
                        _hasHeartbeat = true;
                        HeartbeatValue = value;
                        _heartbeatChangedAt = now;
                        HeartbeatError = "等待 PLC 心跳翻转";
                    }
                    else if (HeartbeatValue != value)
                    {
                        // 两种翻转都有效：0→1 和 1→0。翻转后重新开始“不变化”计时。
                        HeartbeatValue = value;
                        _heartbeatChangedAt = now;
                        LastHeartbeatChangeTime = DateTime.Now;
                        if (HeartbeatHealthy == false)
                        {
                            // 仅从等待状态转为正常时记录一次，不在每次翻转时刷成功日志。
                            WriteDeviceLog(LogRiskLevel.Low, "Heartbeat", "PLC 心跳正常，回环成功");
                        }
                        HeartbeatHealthy = true;
                        HeartbeatError = "";
                    }
                    else if (now - _heartbeatChangedAt >= unchangedTimeoutMs)
                    {
                        // 心跳值保持不变，但读取可能一直成功；这种情况也不能认为 PLC 正常。
                        // 这里产生的异常与 DB 不存在、读写超时一起交给下面的故障分支处理。
                        throw new TimeoutException("PLC 心跳连续 " + unchangedTimeoutMs + " ms 未变化");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 应用停止属于主动取消，释放会话后让后台退出，不生成心跳故障日志。
                ResetPlcAfterFailure();
                throw;
            }
            catch (Exception ex)
            {
                string error = "心跳监测失败：" + ex.GetBaseException().Message;
                // 先关闭会话并清除旧心跳，再保存故障原因，避免清理动作把错误提示覆盖掉。
                // 关闭后 IsConnected=false；本方法不立即重连，由后台原有重连步骤接手。
                ResetPlcAfterFailure();
                HeartbeatError = error;
                LastCommunicationError = error;
                LastError = error;
                WriteDeviceLog(LogRiskLevel.Medium, "Heartbeat", error, success: false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// 清除当前会话的心跳基准、健康标志及展示时间，不发送任何 PLC 报文。
        /// 连接建立、主动断开、故障释放都会调用，保证下一次连接必须重新观察到翻转。
        /// _heartbeatChangedAt 的旧值无需单独清零，因为 _hasHeartbeat=false 后首次采样一定覆盖它。
        /// </summary>
        private void ResetHeartbeat()
        {
            _hasHeartbeat = false;
            HeartbeatValue = null;
            HeartbeatHealthy = false;
            HeartbeatError = "尚未检测";
            LastHeartbeatChangeTime = null;
        }

        /// <summary>
        /// 主动关闭 S7 会话，清除心跳状态；保留 LastConnectTime 供查询最后连接时间。
        /// 本方法不修改 AutoReconnect；开启自动重连时，后台下一次检查仍会重新连接。
        /// </summary>
        /// <param name="cancellationToken">用于取消等待通信锁；获得锁后执行同步关闭。</param>
        public async Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                bool wasConnected = IsConnected;
                if (_plc != null)
                {
                    _plc.Close();
                    _plc = null;
                }
                ResetHeartbeat();
                LastError = "";
                if (wasConnected)
                {
                    WriteDeviceLog(LogRiskLevel.Medium, "Disconnect", "已主动断开连接");
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                WriteDeviceLog(LogRiskLevel.Medium, "Disconnect", $"断开连接失败：{ex.Message}", success: false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PlcReadResult> ReadDbAsync(int dbNumber, int startByte, int length,
            CancellationToken cancellationToken = default, bool writeLog = true)
        {
            PlcReadResult result = new();
            Stopwatch stopwatch = Stopwatch.StartNew();

            await _gate.WaitAsync(cancellationToken);
            try
            {
                Plc? plc = _plc;
                if (plc == null || !plc.IsConnected)
                {
                    return FailRead(result, $"PLC[{Name}] 未连接", writeLog);
                }

                try
                {
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(_timeout);
                    result.Data = await plc.ReadBytesAsync(DataType.DataBlock, dbNumber, startByte, length, timeout.Token);
                    result.Success = true;
                    LastCommunicationError = "";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    ResetPlcAfterFailure();
                    throw;
                }
                catch (OperationCanceledException)
                {
                    ResetPlcAfterFailure();
                    result = FailRead(result, $"PLC[{Name}] 读取 DB{dbNumber} 起始={startByte} 长度={length} 超时，连接已关闭", writeLog);
                }
                catch (Exception ex)
                {
                    result = FailRead(result, $"读取 DB{dbNumber} 起始={startByte} 长度={length} 失败：{ex.Message}", writeLog);
                }

                if (writeLog && result.Success && result.Data is not null)
                {
                    WriteDeviceLog(LogRiskLevel.Low, "ReadDb",
                        $"读取 DB{dbNumber} 成功，{result.Data.Length} 字节",
                        $"DB{dbNumber}; 起始={startByte}; 长度={length}; HEX={Convert.ToHexString(result.Data)}; ASCII=\"{ToAscii(result.Data)}\"",
                        success: true, elapsedMs: stopwatch.ElapsedMilliseconds);
                }

                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PlcWriteResult> WriteDbAsync(int dbNumber, int startByte, byte[] data,
            CancellationToken cancellationToken = default)
        {
            PlcWriteResult result = new();
            Stopwatch stopwatch = Stopwatch.StartNew();

            if (data == null || data.Length == 0)
            {
                result.ErrorMessage = "写入数据不能为空";
                return result;
            }

            await _gate.WaitAsync(cancellationToken);
            try
            {
                Plc? plc = _plc;
                if (plc == null || !plc.IsConnected)
                {
                    return FailWrite(result, $"PLC[{Name}] 未连接");
                }

                try
                {
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(_timeout);
                    await plc.WriteBytesAsync(DataType.DataBlock, dbNumber, startByte, data, timeout.Token);
                    result.Success = true;
                    LastCommunicationError = "";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    ResetPlcAfterFailure();
                    throw;
                }
                catch (OperationCanceledException)
                {
                    ResetPlcAfterFailure();
                    result = FailWrite(result, $"PLC[{Name}] 写入 DB{dbNumber} 起始={startByte} 长度={data.Length} 超时，连接已关闭，写入结果不确定");
                }
                catch (Exception ex)
                {
                    result = FailWrite(result, $"写入 DB{dbNumber} 起始={startByte} 长度={data.Length} 失败：{ex.Message}");
                }

                if (result.Success)
                {
                    WriteDeviceLog(LogRiskLevel.Low, "WriteDb",
                        $"写入 DB{dbNumber} 成功，{data.Length} 字节",
                        $"DB{dbNumber}; 起始={startByte}; HEX={Convert.ToHexString(data)}; ASCII=\"{ToAscii(data)}\"",
                        success: true, elapsedMs: stopwatch.ElapsedMilliseconds);
                }

                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>连接失败后丢弃当前连接对象，下一次重连时重新创建（调用方需持有 _gate）</summary>
        private void ResetPlcAfterFailure()
        {
            ResetHeartbeat();
            if (_plc == null)
            {
                return;
            }

            try
            {
                _plc.Close();
            }
            catch
            {
                /// 连接本就失败，关闭异常忽略即可
            }

            _plc = null;
        }

        /// <summary>报文按可打印 ASCII 渲染，不可见字节用点代替，便于人工阅读。</summary>
        private static string ToAscii(byte[] data)
        {
            char[] chars = new char[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                chars[i] = data[i] >= 32 && data[i] <= 126 ? (char)data[i] : '.';
            }
            return new string(chars);
        }

        /// <summary>
        /// 写一条设备交互日志（便捷封装）：自动补 DeviceType 对应分类、模块名 "PLC/{Name}"、目标设备名与设备 IP，
        /// 失败时按风险等级标记，由 ILogService 统一记录。
        /// </summary>
        /// <param name="riskLevel">风险等级：正常交互 Low，失败 Medium</param>
        /// <param name="action">动作，如 Connect / Disconnect / ReadDb / WriteDb</param>
        /// <param name="content">摘要</param>
        /// <param name="detail">明细（IP、DB 号、报文 hex 等）</param>
        /// <param name="success">是否成功</param>
        /// <param name="elapsedMs">耗时（毫秒）</param>
        private void WriteDeviceLog(LogRiskLevel riskLevel, string action, string content,
            string? detail = null, bool success = true, long elapsedMs = 0)
        {
            LogEntry entry = LogEntry.Create(_logCategory, riskLevel, $"{_modulePrefix}/{Name}", action, content);
            entry.Detail = detail ?? "";
            entry.Target = Name;
            entry.IpAddress = Config.Ip;
            entry.Success = success;
            entry.ElapsedMs = elapsedMs;
            _logService.Write(entry);
        }

        /// <summary>
        /// 连接失败日志（带限流）：后台重连每 5 秒重试时同一台设备最多每 30 秒记一条，
        /// 避免现场断线期间把日志表刷满；连接成功后重置限流状态。
        /// </summary>
        /// <param name="message">失败原因</param>
        /// <param name="elapsedMs">本次尝试耗时（毫秒）</param>
        private void WriteConnectFailureLog(string message, long elapsedMs)
        {
            DateTime now = DateTime.Now;
            if (now - _lastConnectFailureLogAt < ConnectFailureLogInterval)
            {
                return;
            }

            _lastConnectFailureLogAt = now;
            WriteDeviceLog(LogRiskLevel.Medium, "Connect", message, success: false, elapsedMs: elapsedMs);
        }

        /// <summary>读取失败时设置 LastCommunicationError；后台轮询可关闭逐次日志</summary>
        private PlcReadResult FailRead(PlcReadResult result, string error, bool writeLog = true)
        {
            LastCommunicationError = error;
            result.Success = false;
            result.ErrorMessage = error;
            if (writeLog)
            {
                WriteDeviceLog(LogRiskLevel.Medium, "ReadDb", error, success: false);
            }

            return result;
        }

        /// <summary>写入失败时设置 LastCommunicationError 并记录日志</summary>
        private PlcWriteResult FailWrite(PlcWriteResult result, string error)
        {
            LastCommunicationError = error;
            result.Success = false;
            result.ErrorMessage = error;
            WriteDeviceLog(LogRiskLevel.Medium, "WriteDb", error, success: false);
            return result;
        }
    }
}
