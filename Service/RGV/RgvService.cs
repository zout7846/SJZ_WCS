using System.Collections.Concurrent;
using System.Net.Sockets;
using Interface.Logs;
using Interface.PLC;
using Microsoft.Extensions.Configuration;
using Model.Logs;
using Model.PLC;
using Model.RGV;
using Service.Protocol;

namespace Service.RGV;

/// <summary>
/// RGV 状态采集与受控下发。同车采集、下发串行化，写入前重新采集而不依赖缓存。
/// DB20/21/22 使用 12 月确认版，TCP 读取按车隔离。
/// </summary>
public sealed class RgvService : IRgvService
{
    private const byte GoToSafePosition = 1; // DB21.DBB14 命令值 1，去设备预设的安全位置。

    private readonly IPlcService _plc;
    private readonly ILogService _logs;
    private readonly int _staleAfterMs;
    private readonly IConfiguration _configuration;
    private readonly ConcurrentDictionary<string, RgvScannerConnection> _scanners = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, RgvSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    // 状态采集日志按车号限流，避免链路抖动时每条报文都写一条 syslog。
    private static readonly TimeSpan StateLogInterval = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, DateTime> _lastStateLogAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>连接仍由 PLC 后台管理；这里只管理 RGV 专用协议。</summary>
    public RgvService(IPlcService plc, ILogService logs, IConfiguration configuration)
    {
        _plc = plc;
        _logs = logs;
        _configuration = configuration;
        _staleAfterMs = Math.Clamp(configuration.GetValue("RgvSettings:StaleAfterMs", 5000), 100, 60000);
    }

    /// <summary>返回全部配置的 RGV，尚未采集的车也显示为未就绪。</summary>
    public IReadOnlyList<RgvSnapshot> GetSnapshots() => _plc.GetConfigs().Where(IsRgv)
        .Select(config => GetSnapshot(config.Name)!).ToList();

    /// <summary>缓存只供监控使用；连接已断开时即时修正连接状态，旧成功报文不会成为下发依据。</summary>
    public RgvSnapshot? GetSnapshot(string name)
    {
        var config = _plc.GetConfig(name);
        if (config == null || !IsRgv(config)) return null;
        var snapshot = _snapshots.TryGetValue(name, out var cached) ? cached : Empty(config, "尚未采集");
        return snapshot with { Connected = _plc.IsConnected(name) };
    }

    /// <summary>并行采集各台车；未配置 IP/未连接的车不发送 S7 请求。</summary>
    public async Task PollOnceAsync(CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(_plc.GetConfigs().Where(IsRgv)
            .Select(config => RefreshAsync(config.Name, cancellationToken)));
    }

    /// <summary>同车协议操作共用信号量，避免采集读到自身下发的半包。</summary>
    public async Task<RgvSnapshot> RefreshAsync(string name, CancellationToken cancellationToken = default)
    {
        var config = RequireRgv(name);
        var gate = _gates.GetOrAdd(config.Name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try { return await ReadCoreAsync(config, cancellationToken); }
        finally { gate.Release(); }
    }

    /// <summary>确认当前车载任务已接货，再取同一次接货的 DB22 条码。</summary>
    public async Task<string> ReadPalletNoAsync(string name, int expectedTaskNo, CancellationToken cancellationToken = default,
        string? expectedPalletNo = null)
    {
        RgvSnapshot snapshot = await RefreshAsync(name, cancellationToken);
        if (!snapshot.IsFresh || !snapshot.Connected || !IsSameTask(snapshot, expectedTaskNo, expectedPalletNo)
            || snapshot.Status?.GoodsState != 2 || snapshot.Feedback?.DeliverRequest != 1)
            throw new InvalidOperationException("等待本任务接货完成且RGV申请送货");
        if (string.IsNullOrWhiteSpace(snapshot.Feedback.PalletNo))
            throw new InvalidOperationException("等待DB22有效托盘码");
        LogTaskNoFallback(name, snapshot, expectedTaskNo, expectedPalletNo);
        return snapshot.Feedback.PalletNo;
    }

    /// <summary>确认接货完成后短连本车相机。扫码前后都核对车载任务和 DB22。</summary>
    public async Task<RgvPickupCodes> ReadPickupCodesAsync(string name, int expectedTaskNo,
        CancellationToken cancellationToken = default, string? expectedPalletNo = null)
    {
        PlcConfig config = RequireRgv(name);
        RgvScannerConnection scanner = _scanners.GetOrAdd(config.Name, _ => new RgvScannerConnection());
        // 每辆车各用一把锁。同车请求排队，不同车辆的连接、发送和接收可同时进行。
        await scanner.Gate.WaitAsync(cancellationToken);
        try
        {
            string plcCode = await CheckPickupAsync(config.Name, expectedTaskNo, null, cancellationToken, expectedPalletNo);
            if (!TryGetScannerEndpoint(config.Name, out string address, out int port))
                throw new RgvPickupScanException("本车 TCP 相机端点未配置或与其他车辆重复", plcCode, null);

            int timeoutMs = Math.Clamp(_configuration.GetValue("RgvSettings:ScannerTimeoutMs", 2000), 100, 30000);
            string? tcpCode = null;
            string? scanError = null;
            try
            {
                tcpCode = await scanner.ScanAsync(address, port, timeoutMs, cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                scanError = "TCP 相机触发或接收超时";
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                scanError = "TCP 扫码异常：" + ex.Message;
            }

            // 相机等待期间车载状态可能变化，不能用旧任务的应答给新任务验收。
            string current = await CheckPickupAsync(config.Name, expectedTaskNo, tcpCode, cancellationToken,
                expectedPalletNo);
            if (scanError != null)
                throw new RgvPickupScanException(scanError, current, tcpCode);
            if (string.IsNullOrWhiteSpace(current))
                throw new RgvPickupScanException("RGV 未返回托盘号", current, tcpCode);
            if (!string.IsNullOrWhiteSpace(plcCode) && current != plcCode)
                throw new InvalidOperationException("等待DB22托盘码稳定后重新核验");
            return new RgvPickupCodes(current, tcpCode!);
        }
        finally { scanner.Gate.Release(); }
    }

    private async Task<string> CheckPickupAsync(string name, int expectedTaskNo, string? tcpCode,
        CancellationToken cancellationToken, string? expectedPalletNo = null)
    {
        RgvSnapshot snapshot = await RefreshAsync(name, cancellationToken);
        if (!snapshot.IsFresh || !snapshot.Connected || !IsSameTask(snapshot, expectedTaskNo, expectedPalletNo)
            || snapshot.Status?.GoodsState != 2 || snapshot.Feedback == null
            || snapshot.Feedback.DeliverRequest != 1 && (snapshot.Status.Alarm == 0 && snapshot.Command?.Response != 2))
            throw new InvalidOperationException("等待本任务接货完成且 RGV 申请送货");
        string plcCode = snapshot.Feedback.PalletNo;
        if (snapshot.Status.Alarm != 0 || snapshot.Command?.Response == 2)
            throw new RgvPickupScanException("RGV 接货识别异常", plcCode, tcpCode);
        LogTaskNoFallback(name, snapshot, expectedTaskNo, expectedPalletNo);
        return plcCode;
    }

    /// <summary>
    /// 车辆回显任务号一致；不一致时用 DB22 托盘码兜底认定同一任务。
    /// 车上有货且托盘号与本任务一致，按本任务继续接货核验是安全的。
    /// </summary>
    private static bool IsSameTask(RgvSnapshot snapshot, int expectedTaskNo, string? expectedPalletNo)
    {
        if (snapshot.Status?.TaskNo == expectedTaskNo) return true;
        if (string.IsNullOrWhiteSpace(expectedPalletNo) || string.IsNullOrWhiteSpace(snapshot.Feedback?.PalletNo))
            return false;
        return string.Equals(snapshot.Feedback.PalletNo.Trim(), expectedPalletNo.Trim(), StringComparison.Ordinal);
    }

    /// <summary>用了托盘号兜底就留一条告警日志，便于追查车辆任务号为什么对不上。</summary>
    private void LogTaskNoFallback(string name, RgvSnapshot snapshot, int expectedTaskNo, string? expectedPalletNo)
    {
        if (snapshot.Status?.TaskNo == expectedTaskNo || string.IsNullOrWhiteSpace(expectedPalletNo)) return;
        WriteLog(name, "任务号异常",
            "车辆回显任务号 " + (snapshot.Status?.TaskNo.ToString() ?? "未知") + " 与任务 " + expectedTaskNo
            + " 不一致，已按 DB22 托盘码 " + (snapshot.Feedback?.PalletNo ?? "") + " 认定本任务");
    }

    /// <summary>
    /// 异常点人工核验：车辆在安全检查口停稳载货时直接触发本车相机扫码，
    /// 不参考接货/送货申请；扫码前后都核对车载任务和货物状态，避免把其他任务的结果当作本次核验。
    /// </summary>
    public async Task<string> ScanPalletAtFaultAsync(string name, int expectedTaskNo, CancellationToken token)
    {
        PlcConfig config = RequireRgv(name);
        RgvSnapshot snapshot = await RefreshAsync(name, token);
        if (!snapshot.IsFresh || !snapshot.Connected
            || snapshot.Status is not { GoodsState: 2, RunState: 0 } status || status.TaskNo != expectedTaskNo)
            throw new InvalidOperationException("等待RGV在安全检查口停稳并确认载货");

        RgvScannerConnection scanner = _scanners.GetOrAdd(config.Name, _ => new RgvScannerConnection());
        // 与接货扫码共用同一把车锁：同一时间只允许一个 TCP 扫码连接。
        await scanner.Gate.WaitAsync(token);
        try
        {
            if (!TryGetScannerEndpoint(config.Name, out string address, out int port))
                throw new InvalidOperationException("本车 TCP 相机端点未配置或与其他车辆重复");

            int timeoutMs = Math.Clamp(_configuration.GetValue("RgvSettings:ScannerTimeoutMs", 2000), 100, 30000);
            string? code = null;
            string? error = null;
            try
            {
                code = await scanner.ScanAsync(address, port, timeoutMs, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                error = "TCP 相机触发或接收超时";
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                error = "TCP 扫码异常：" + ex.Message;
            }

            RgvSnapshot current = await RefreshAsync(name, token);
            bool stillAtFault = current.IsFresh && current.Connected
                && current.Status is { GoodsState: 2, RunState: 0 } now && now.TaskNo == expectedTaskNo;
            WriteLog(config.Name, "异常点扫码",
                "托盘=" + (string.IsNullOrWhiteSpace(code) ? "未取得" : code) + (error == null ? "" : "；" + error),
                success: error == null && stillAtFault);
            if (error != null || !stillAtFault) return "";
            return (code ?? "").Trim();
        }
        finally { scanner.Gate.Release(); }
    }

    public async Task RequestPickupResetAsync(string name, int expectedTaskNo, CancellationToken token)
    {
        PlcConfig config = RequireRgv(name);
        if (!config.Rgv.WriteEnabled) throw new InvalidOperationException("当前 RGV 写入未启用");
        SemaphoreSlim gate = _gates.GetOrAdd(config.Name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            RgvSnapshot snapshot = await ReadCoreAsync(config, token);
            if (!snapshot.IsFresh || !snapshot.Connected || snapshot.Status is not { GoodsState: 2, RunState: 0 } status
                || status.TaskNo != expectedTaskNo || snapshot.Command?.TaskNo != expectedTaskNo)
                throw new InvalidOperationException("等待原车载任务停稳并确认仍有货");
            if (snapshot.Command.Response == 3) return;
            // 车辆已停稳载货时 response=1 表示原任务已发布但车辆未回清，允许继续复位，
            // 否则接货异常会一直卡在“等待 RGV 消费当前下发指令”。
            if (snapshot.Command.Response is not (0 or 1 or 2))
                throw new InvalidOperationException("等待 RGV 消费当前下发指令");

            // DB21.DBW0 写 3 复位，保留任务号和接送货地址；响应按大端 INT 写入，与采集解码保持一致。
            PlcWriteResult result = await _plc.WriteDbAsync(config.Name, config.Rgv.CommandDbNumber, RgvCodec.CommandResponseOffset, [0, 3], token);
            if (!result.Success) throw new IOException("RGV 复位请求失败：" + result.ErrorMessage);
            _snapshots[config.Name] = Empty(config, "等待 RGV 复位回执");
        }
        finally { gate.Release(); }
    }

    public async Task ReportPickupFaultAsync(string name, int expectedTaskNo, CancellationToken token)
    {
        PlcConfig config = RequireRgv(name);
        if (!config.Rgv.WriteEnabled) throw new InvalidOperationException("当前 RGV 写入未启用");
        SemaphoreSlim gate = _gates.GetOrAdd(config.Name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            RgvSnapshot snapshot = await ReadCoreAsync(config, token);
            if (!snapshot.IsFresh || !snapshot.Connected || snapshot.Status is not { GoodsState: 2, RunState: 0 } status
                || status.TaskNo != expectedTaskNo || snapshot.Command?.TaskNo != expectedTaskNo)
                throw new InvalidOperationException("等待原车载任务停稳并确认仍有货");
            if (snapshot.Command.Response == 2 && snapshot.Command.AvoidancePosition == GoToSafePosition) return;
            // response=1 时车辆仍持有原任务但已停稳载货，允许补发异常响应，避免异常流程死等。
            if (snapshot.Command.Response is not (0 or 1 or 2))
                throw new InvalidOperationException("等待 RGV 消费当前下发指令");
            await WriteCommandAsync(config, RgvCodec.SafePositionOffset, [0, 0, 0, GoToSafePosition], token);
            await WriteCommandAsync(config, RgvCodec.CommandResponseOffset, [0, 2], token); // 避让任务先写，异常响应最后发布。
        }
        finally { gate.Release(); }
    }

    private async Task WriteCommandAsync(PlcConfig config, int offset, byte[] data, CancellationToken token)
    {
        PlcWriteResult result = await _plc.WriteDbAsync(config.Name, config.Rgv.CommandDbNumber, offset, data, token);
        if (!result.Success) throw new IOException(result.ErrorMessage);
    }

    public bool ScannerConfigured(string name) => TryGetScannerEndpoint(name, out _, out _);

    public bool ScannerScanning(string name) => _scanners.TryGetValue(name, out RgvScannerConnection? scanner)
        && scanner.IsScanning;

    private bool TryGetScannerEndpoint(string name, out string address, out int port)
    {
        if (!ReadScannerEndpoint(name, out address, out port)) return false;
        // 一个 TCP 端点只归一台车。重复配置的两台车都显示为待配置，防止扫码串车。
        foreach (IConfigurationSection scanner in _configuration.GetSection("RgvSettings:Scanners").GetChildren())
        {
            if (string.Equals(scanner.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (ReadScannerEndpoint(scanner.Key, out string otherAddress, out int otherPort)
                && port == otherPort && string.Equals(address, otherAddress, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private bool ReadScannerEndpoint(string name, out string address, out int port)
    {
        string key = "RgvSettings:Scanners:" + name;
        address = _configuration[key + ":Ip"]?.Trim() ?? "";
        return int.TryParse(_configuration[key + ":Port"], out port) && port is >= 1 and <= 65535
            && address.Length > 0 && !address.Equals("xxxx", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 下发一台 RGV 的任务：检查实时状态，写 DB21 的任务号及本阶段目标，
    /// 读回核对后将 DB21.DBW0 置 1，保留 DBB2~3。
    /// </summary>
    /// <param name="name">数据库配置的车号，例如 RGV01。</param>
    /// <param name="request">任务号、接货地、送货地及接货或送货阶段。</param>
    /// <param name="cancellationToken">取消本次操作。</param>
    public async Task<RgvDispatchResult> DispatchAsync(string name, RgvDispatchRequest request, CancellationToken cancellationToken = default)
    {
        var config = RequireRgv(name);
        if (!config.Rgv.WriteEnabled) return new(false, "RGV 任务写入未开启，请先确认地址映射和握手复位规则");
        if (AddressError(config.Rgv) is { } addressError) return new(false, addressError);
        // 一次只下发一个阶段：接货只认 ReceiveStation，送货只认 DeliverStation。
        int stageStation = request.IsDelivery ? request.DeliverStation : request.ReceiveStation;
        if (request.TaskNo <= 0 || stageStation <= 0)
            return new(false, "任务号和本阶段目的地必须为正 DINT，不支持截断 WCS 任务号");

        var gate = _gates.GetOrAdd(config.Name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        var writeStarted = false;
        try
        {
            var snapshot = await ReadCoreAsync(config, cancellationToken);
            if (!snapshot.IsFresh || !snapshot.Connected) return new(false, snapshot.Error, CommunicationFailure: true);
            var status = snapshot.Status!;
            var feedback = snapshot.Feedback!;
            var command = snapshot.Command!;
            if (!request.IsResend && !request.IsDelivery && command.Response == 1 && Matches(command, request))
                return new(true, "相同接货报文已发布", AlreadyPublished: true);
            if (status.Alarm != 0 || status.Mode != 1 || status.RunState != 0)
                return new(false, "RGV 必须无报警、自动模式且输送停止后才能下发");

            if (request.IsResend)
            {
                // PLC 发出 DB22.DBB14=1 才能重发。部分车复位后只发送货申请(DB22.13=1)且不置重发位，
                // 此时按送货申请放行，避免接货异常永久卡在握手；复位回执 3 允许直接覆盖下发。
                bool resendReady = feedback.ResendRequest == 1
                    || (request.IsDelivery && feedback.DeliverRequest == 1);
                if (!resendReady || command.Response is not (0 or 1 or 3)
                    || !TaskMatches(status, feedback, request) || command.TaskNo != request.TaskNo
                    || status.GoodsState != (request.IsDelivery ? 2 : 1))
                    return new(false, "等待同任务的避让重发握手");
            }
            else if (request.IsDelivery)
            {
                if (command.Response is not (0 or 1) || feedback.ResendRequest != 0
                    || !TaskMatches(status, feedback, request)
                    || status.GoodsState != 2 || feedback.DeliverRequest != 1)
                    return new(false, "等待同任务有货且申请送货");
            }
            else if (!snapshot.CanReceive)
            {
                return new(false, "等待RGV无任务、无货且DB21.0就绪");
            }

            int targetOffset = request.IsDelivery ? RgvCodec.DeliverStationOffset : RgvCodec.ReceiveStationOffset;
            int otherOffset = request.IsDelivery ? RgvCodec.ReceiveStationOffset : RgvCodec.DeliverStationOffset;
            int target = request.IsDelivery ? request.DeliverStation : request.ReceiveStation;
            byte[] taskNumber = new byte[4];
            byte[] destination = new byte[4];
            S7Codec.WriteInt32(taskNumber, 0, request.TaskNo);
            S7Codec.WriteInt32(destination, 0, target);
            writeStarted = true;
            // 空闲时 1 表示就绪。先把它置 0，再写载荷，防止 PLC 把半份报文当成新任务；
            // 复位回执 3 也要先清 0，读回校验才可能通过。
            if (command.Response is 1 or 3)
            {
                var begin = await _plc.WriteDbAsync(name, config.Rgv.CommandDbNumber, RgvCodec.CommandResponseOffset, [0, 0], cancellationToken);
                if (!begin.Success) return new(false, "RGV 就绪标志切换结果待核对：" + begin.ErrorMessage, CommunicationFailure: true);
            }
            // 一次性只发接货或送货：只写本阶段目标，另一阶段清 0，避免两条路线同时下发。
            await WriteCommandAsync(config, RgvCodec.CommandTaskOffset, taskNumber, cancellationToken);
            await WriteCommandAsync(config, otherOffset, new byte[4], cancellationToken);
            await WriteCommandAsync(config, targetOffset, destination, cancellationToken);
            RgvCommandData readBack = RgvCodec.DecodeCommand(await ReadAsync(config, config.Rgv.CommandDbNumber, RgvCodec.CommandLength, cancellationToken));
            if (readBack.TaskNo != request.TaskNo || (request.IsDelivery ? readBack.DeliverStation : readBack.ReceiveStation) != target
                || readBack.Response != 0)
                return new(false, "任务数据读回不一致，未置下发完成，请检查设备", CommunicationFailure: true);
            // 标志最后写，避免 PLC 在任务号/目的地尚未完整时开始执行。
            var published = await _plc.WriteDbAsync(name, config.Rgv.CommandDbNumber, RgvCodec.CommandResponseOffset, [0, 1], cancellationToken);
            if (!published.Success)
                return new(false, "下发完成标志写入结果不确定，请先采集设备状态，禁止盲目重发：" + published.ErrorMessage, CommunicationFailure: true);
            WriteLog(config.Name, "任务下发", $"RGV任务 {request.TaskNo}，接货 {request.ReceiveStation}，送货 {request.DeliverStation}，送货阶段={request.IsDelivery}");
            return new(true, "任务已写入并置下发完成；尚不代表 PLC 已接收或任务已完成");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logs.WriteException(LogCategory.System, LogRiskLevel.High, "RGV", "Error",
                    "RGV[" + name + "] 下发失败", ex);
            return new(false, "RGV 通讯失败，请采集状态后核对下发结果：" + ex.Message, CommunicationFailure: true);
        }
        finally
        {
            if (writeStarted) _snapshots[config.Name] = Empty(config, "下发后等待重新采集");
            gate.Release();
        }
    }

    /// <summary>
    /// 本阶段完成后的 DB21 清理：接货完成只清接货地和送货地，任务号保留给送货阶段；
    /// 送货完成连任务号一起清。清理前核对 DB21 任务号，避免清掉车辆正在执行的新任务。
    /// </summary>
    public async Task ClearCompletedStageAsync(string name, int taskNo, bool delivery, CancellationToken token = default)
    {
        PlcConfig config = RequireRgv(name);
        if (!config.Rgv.WriteEnabled) throw new InvalidOperationException("当前 RGV 写入未启用");
        SemaphoreSlim gate = _gates.GetOrAdd(config.Name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            RgvSnapshot snapshot = await ReadCoreAsync(config, token);
            if (!snapshot.IsFresh || !snapshot.Connected || snapshot.Command == null)
                throw new IOException("等待 " + name + " 实时状态：" + snapshot.Error);
            if (taskNo > 0 && snapshot.Command.TaskNo != taskNo)
                throw new InvalidOperationException("DB21 任务号 " + snapshot.Command.TaskNo + " 与完成任务 " + taskNo + " 不一致，未清理");

            int offset = delivery ? RgvCodec.CommandTaskOffset : RgvCodec.ReceiveStationOffset;
            int length = delivery ? 12 : 8; // 送货清任务号+两个目的地；接货只清两个目的地。
            PlcWriteResult cleared = await _plc.WriteDbAsync(config.Name, config.Rgv.CommandDbNumber, offset, new byte[length], token);
            if (!cleared.Success) throw new IOException("DB21 清理失败：" + cleared.ErrorMessage);
            // 就绪标志恢复为 1，响应按大端 INT 写入，避免采集按 INT 解码时报协议错误。
            PlcWriteResult ready = await _plc.WriteDbAsync(config.Name, config.Rgv.CommandDbNumber,
                RgvCodec.CommandResponseOffset, [0, 1], token);
            if (!ready.Success) throw new IOException("DB21 就绪标志恢复失败：" + ready.ErrorMessage);
            WriteLog(config.Name, "任务完成", $"任务 {taskNo} {(delivery ? "送货" : "接货")}完成，DB21 已清理");
        }
        finally { gate.Release(); }
    }

    /// <summary>失败也发布新快照；DB20 可单独监控，未确认任务/反馈映射时不读取这些地址。</summary>
    private async Task<RgvSnapshot> ReadCoreAsync(PlcConfig config, CancellationToken cancellationToken)
    {
        var snapshot = Empty(config, "");
        try
        {
            if (!snapshot.Connected) throw new IOException("RGV 未连接");
            if (config.Rgv.StatusDbNumber <= 0) throw new InvalidOperationException("RGV 状态 DB 未配置");
            snapshot = snapshot with { Status = RgvCodec.DecodeStatus(await ReadAsync(config, config.Rgv.StatusDbNumber, RgvCodec.StatusLength, cancellationToken)) };
            if (AddressError(config.Rgv) is { } addressError) throw new InvalidOperationException(addressError);
            snapshot = snapshot with { Feedback = RgvCodec.DecodeFeedback(await ReadAsync(config, config.Rgv.FeedbackDbNumber, RgvCodec.FeedbackLength, cancellationToken)) };
            snapshot = snapshot with { Command = RgvCodec.DecodeCommand(await ReadAsync(config, config.Rgv.CommandDbNumber, RgvCodec.CommandLength, cancellationToken)), Success = true };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { snapshot = snapshot with { Success = false, Error = ex.Message }; }
        // 时间取本轮开始时刻，避免后续慢读取把过旧的 DB20 状态伪装成新数据。
        snapshot = snapshot with { Connected = _plc.IsConnected(config.Name) };
        if (!_snapshots.TryGetValue(config.Name, out var previous) || previous.Error != snapshot.Error)
        {
            WriteLog(config.Name, "状态采集", snapshot.Success ? "RGV 状态采集恢复" : snapshot.Error, snapshot.Success);
        }
        _snapshots[config.Name] = snapshot;
        return snapshot;
    }

    /// <summary>读失败不能用空数组解码，否则错误状态可能变成全部为零。</summary>
    private async Task<byte[]> ReadAsync(PlcConfig config, int db, int length, CancellationToken token)
    {
        var result = await _plc.ReadDbAsync(config.Name, db, 0, length, token, false);
        if (!result.Success) throw new IOException($"DB{db} 读取失败：{result.ErrorMessage}");
        return result.Data;
    }

    private RgvSnapshot Empty(PlcConfig config, string error) => new()
    {
        Name = config.Name, Connected = _plc.IsConnected(config.Name), UpdatedAt = DateTimeOffset.UtcNow,
        Error = error, StaleAfterMs = _staleAfterMs, StatusDbNumber = config.Rgv.StatusDbNumber,
        CommandDbNumber = config.Rgv.CommandDbNumber, FeedbackDbNumber = config.Rgv.FeedbackDbNumber,
        WriteEnabled = config.Rgv.WriteEnabled
    };

    /// <summary>拒绝读写区重叠配置；错误配置不能靠开启写入开关绕过。</summary>
    private static string? AddressError(RgvProtocolConfig config) =>
        config.StatusDbNumber <= 0 || config.CommandDbNumber <= 0 || config.FeedbackDbNumber <= 0
            ? "RGV 任务/反馈 DB 映射尚未确认，请配置各车 Rgv.CommandDbNumber 和 Rgv.FeedbackDbNumber"
            : new[] { config.StatusDbNumber, config.CommandDbNumber, config.FeedbackDbNumber }.Distinct().Count() != 3
                ? "RGV 状态、任务、反馈 DB 必须分开，禁止重叠" : null;

    private PlcConfig RequireRgv(string name)
    {
        var config = _plc.GetConfig(name);
        return config != null && IsRgv(config) ? config : throw new ArgumentException("未找到 RGV 设备：" + name);
    }

    private static bool IsRgv(PlcConfig config) => string.Equals(config.DeviceType, "RGV", StringComparison.OrdinalIgnoreCase);
    /// <summary>核对已发布的接货任务号和目标。</summary>
    private static bool Matches(RgvCommandData command, RgvDispatchRequest request)
    {
        return command.TaskNo == request.TaskNo
            && (command.ReceiveStation == request.ReceiveStation || command.ReceiveStation == 0);
    }

    /// <summary>
    /// 车辆回显任务号一致；不一致时用 DB22 托盘码兜底认定同一任务。
    /// 车上有货且托盘号对得上，继续送货是安全的，避免车辆任务号异常把整条线卡死。
    /// </summary>
    private static bool TaskMatches(RgvStatusData status, RgvFeedbackData feedback, RgvDispatchRequest request)
    {
        if (status.TaskNo == request.TaskNo) return true;
        if (string.IsNullOrWhiteSpace(request.PalletNo) || string.IsNullOrWhiteSpace(feedback.PalletNo)) return false;
        return string.Equals(feedback.PalletNo.Trim(), request.PalletNo.Trim(), StringComparison.Ordinal);
    }

    /// <summary>
    /// 采集错误只在原因改变时记录；日志服务异常不能把已经成功的设备写入报告成失败。
    /// 状态采集类日志按车号限流：链路抖动时同一台车 10 秒内只记一条，避免把日志表刷满。
    /// </summary>
    private void WriteLog(string name, string action, string content, bool success = true)
    {
        if (action == "状态采集")
        {
            DateTime now = DateTime.Now;
            if (_lastStateLogAt.TryGetValue(name, out DateTime last) && now - last < StateLogInterval)
                return;
            _lastStateLogAt[name] = now;
        }
        LogRiskLevel riskLevel = LogRiskLevel.Low;
        if (success == false)
        {
            riskLevel = LogRiskLevel.Medium;
        }
        _logs.WriteRgv(riskLevel, "RGV/" + name, action, content, target: name, success: success);
    }
}
