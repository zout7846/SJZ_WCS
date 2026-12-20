using System.Globalization;
using Interface.Logs;
using Interface.Scheduling;
using Interface.Scan;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Model.Dtos;
using Model.Entities;
using Model.Logs;
using Model.Tasks;
using Service.Tasks;
using SqlSugar;

namespace Service.Scan;

/// <summary>
/// 国内模式扫码记录自动上报 WMS：扫码时 PLC 已先收到合格结果，WMS 上报失败按间隔自动重发。
/// 自动重发达到上限后转为发送失败，等待人工补发，避免无限重试刷日志。
/// </summary>
public sealed class WmsScanReportBackgroundService : BackgroundService
{
    private const string StatusPending = "待上报";
    private const string StatusWmsConfirming = "待WMS确认";
    private const string StatusRetry = "待重发";
    private const string StatusSucceeded = "发送成功";
    private const string StatusRejected = "WMS拒绝";
    private const string StatusFailed = "发送失败";

    private readonly ISqlSugarClient _db;
    private readonly IWmsTaskClient _wms;
    private readonly ILogService _logs;
    private readonly IConfiguration _configuration;
    private readonly IServiceScopeFactory _scopeFactory;

    public WmsScanReportBackgroundService(ISqlSugarClient db, IWmsTaskClient wms, ILogService logs,
        IConfiguration configuration, IServiceScopeFactory scopeFactory)
    {
        _db = db;
        _wms = wms;
        _logs = logs;
        _configuration = configuration;
        _scopeFactory = scopeFactory;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int retrySeconds = Math.Clamp(_configuration.GetValue("ScanReportSettings:RetrySeconds", 5), 1, 300);
        int batchSize = Math.Clamp(_configuration.GetValue("ScanReportSettings:BatchSize", 20), 1, 100);
        int maxRetry = Math.Clamp(_configuration.GetValue("ScanReportSettings:MaxRetry", 10), 1, 1000);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RetryOnceAsync(batchSize, maxRetry, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logs.WriteException(LogCategory.System, LogRiskLevel.Medium, "扫码上报", "WmsRetry",
                    "WMS监管码自动重发循环异常", ex);
            }
            try { await FlushPendingPlcAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logs.WriteException(LogCategory.System, LogRiskLevel.Medium, "扫码上报", "PlcFlush",
                    "补写暂缓PLC扫码结果异常", ex);
            }
            // 台账上报完成后自动复检停在待处理/待人工核对的拆垛检验任务。
            try { await AutoCloseInspectionsAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logs.WriteException(LogCategory.System, LogRiskLevel.Medium, "扫码上报", "InspectionRecheck",
                    "拆垛检验自动复检异常", ex);
            }
            // 漏扫不再阻塞系统，不再执行台账锁定逻辑
            try { await Task.Delay(TimeSpan.FromSeconds(retrySeconds), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>按入库顺序取待上报/待重发记录逐条上报，先扫的箱子先上报。</summary>
    private async Task RetryOnceAsync(int batchSize, int maxRetry, CancellationToken token)
    {
        // 扫码接口同步等待 WMS 期间记录一直是“待WMS确认”，后台必须等同步窗口结束后再接手：
        // 否则同一 requestId 会被并发上报，WMS 若按重复流水回 409，会把已接受的结果改写成拒绝。
        int syncSeconds = Math.Clamp(
            _configuration.GetValue("ScanReportSettings:WmsSyncTimeoutSeconds", 9), 1, 60);
        DateTime cutoff = DateTime.Now.AddSeconds(-(syncSeconds + 3));
        using ISqlSugarClient db = _db.CopyNew();
        List<ScanRecord> pending = await db.Queryable<ScanRecord>()
            .Where(x => x.recognitionstatus == "OK"
                && (x.processstatus == StatusRetry
                    || x.processstatus == StatusWmsConfirming && x.receivedat <= cutoff))
            .OrderBy(x => x.id).Take(batchSize).ToListAsync();
        foreach (ScanRecord record in pending)
        {
            token.ThrowIfCancellationRequested();
            await RetryRecordAsync(db, record, maxRetry, token);
        }
    }

    /// <summary>
    /// 逐个站群补写暂缓的 PLC 扫码结果；若该站群仍有前托未完成上报，内部会直接返回等待。
    /// </summary>
    private async Task FlushPendingPlcAsync(CancellationToken token)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        IScanRecordService scan = scope.ServiceProvider.GetRequiredService<IScanRecordService>();
        for (int group = 61; group <= 67; group++)
        {
            token.ThrowIfCancellationRequested();
            await scan.FlushPendingPlcAsync(group, token);
        }
    }

    /// <summary>定期复检停在待处理/待人工核对的国内模式拆垛检验任务，条件满足直接结单。</summary>
    private async Task AutoCloseInspectionsAsync(CancellationToken token)
    {
        using ISqlSugarClient db = _db.CopyNew();
        List<string> pallets = await db.Queryable<TaskInfo>()
            .Where(x => x.businesstype == PlcTaskBusiness.DestackInspection
                && (x.status == 6 || x.status == 9)
                && (x.flowstep == 92 || x.flowstep == 93 || x.flowstep == 95))
            .OrderBy(x => x.id, OrderByType.Desc).Take(20)
            .Select(x => x.palletno).ToListAsync();
        foreach (string pallet in pallets)
        {
            token.ThrowIfCancellationRequested();
            await DestackerFlowBusiness.TryAutoCloseInspectionAsync(db, pallet, _logs, token);
        }
    }

    private async Task RetryRecordAsync(ISqlSugarClient db, ScanRecord record, int maxRetry, CancellationToken token)
    {
        TaskInfo? task = record.taskid is { } taskId ? await db.Queryable<TaskInfo>().InSingleAsync(taskId) : null;
        if (task == null)
        {
            await UpdateAsync(db, record, StatusFailed, "关联任务已不存在，无法上报监管码");
            return;
        }
        if (!task.wmsscanrequired)
        {
            await UpdateAsync(db, record, StatusFailed, "任务不逐箱上报监管码，关闭待确认状态");
            return;
        }
        if (task.wmsoutboundtaskid <= 0)
        {
            await UpdateAsync(db, record, StatusFailed, "WMS出库任务号缺失，无法上报监管码");
            return;
        }

        // 旧版本“待上报”记录在扫码时已经写过 PLC，后台只补 WMS，不再重复写 PLC。
        bool legacyPending = record.processstatus == StatusPending;
        // 扫码枪补发使用独立流水，后台重发必须沿用同一流水，避免 WMS 按新流水重复接收同一箱。
        string requestId = record.scansource == "扫码枪补发"
            ? task.taskno + ":gun:" + record.id
            : task.taskno + ":scan:" + record.id;
        try
        {
            WmsOperationReceipt? receipt = await _wms.ReportOutboundAsync(
                new WmsOutboundReportRequest(requestId, task.wmsoutboundtaskid,
                    record.palletno ?? task.palletno, RegulatoryCode: record.tracecode,
                    Workstation: task.stationno.ToString(CultureInfo.InvariantCulture)), token);
            if (receipt != null)
            {
                record.wmsconfirmedquantity = ToNullableInt(receipt.ConfirmedQuantity);
                record.wmsremainingquantity = ToNullableInt(receipt.RemainingQuantity);
                await UpdateAsync(db, record, StatusSucceeded,
                    "WMS已接收监管码" + (record.retrycount > 0
                        ? "（自动重发 " + record.retrycount + " 次后成功）" : ""), 1);
                // 同步台账确认数量：确认达到计划且剩余为 0 时视为全部上报完成。
                await DestackQuantityStore.UpdateWmsReceiptAsync(db, record.palletno ?? task.palletno,
                    record.wmsconfirmedquantity ?? 0, record.wmsremainingquantity ?? 0, token, record.taskid);
                // 自动重发成功且剩余为 0 时触发一次自动复检。
                if (record.wmsremainingquantity == 0)
                    await DestackerFlowBusiness.TryAutoCloseInspectionAsync(db, record.palletno ?? task.palletno,
                        _logs, token);
                if (!legacyPending) await ResolvePlcAsync(record.id, token);
                return;
            }
            await FailOrRetryAsync(db, record, maxRetry, "WMS未返回有效回执");
        }
        catch (WmsReportRejectedException ex)
        {
            // 监管码重复或与本托物料批次不符属于业务拒绝，PLC 必须收到不合格，重发不会改变结果。
            await UpdateAsync(db, record, legacyPending ? StatusFailed : StatusRejected,
                "WMS拒绝监管码：" + ex.Message, legacyPending ? 0 : 2);
            if (!legacyPending) await ResolvePlcAsync(record.id, token);
        }
        catch (ArgumentException ex)
        {
            await UpdateAsync(db, record, legacyPending ? StatusFailed : StatusRejected,
                "监管码上报参数无效：" + ex.Message, legacyPending ? 0 : 2);
            if (!legacyPending) await ResolvePlcAsync(record.id, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            // 超时/通讯异常不写 PLC，保持待重发，等 WMS 恢复后给出明确结论。
            await FailOrRetryAsync(db, record, maxRetry, ex.Message);
        }
    }

    private async Task FailOrRetryAsync(ISqlSugarClient db, ScanRecord record, int maxRetry, string reason)
    {
        record.retrycount += 1;
        // 达到自动重发上限后转发送失败，等待人工核对补发，避免无限重试刷日志。
        if (record.retrycount >= maxRetry)
        {
            await UpdateAsync(db, record, StatusFailed,
                "WMS上报未确认且已达到自动重发上限（" + maxRetry + " 次）：" + reason + "，请人工核对后补发", 0);
            return;
        }
        // 按现场要求：WMS 未明确拒绝前，PLC 不写合格结果，后台继续等待恢复。
        await UpdateAsync(db, record, StatusRetry,
            "WMS上报未确认，等待自动重发（第 " + record.retrycount + "/" + maxRetry + " 次）：" + reason, 0);
    }

    private async Task ResolvePlcAsync(long recordId, CancellationToken token)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        IScanRecordService scan = scope.ServiceProvider.GetRequiredService<IScanRecordService>();
        await scan.ResolvePlcAsync(recordId, token);
    }

    // 漏扫台账锁定已移除：漏扫不再阻塞系统运行，扫码归属继续按台账顺序。

    private static async Task UpdateAsync(ISqlSugarClient db, ScanRecord record, string status, string message,
        int plcresult = 0)
    {
        record.processstatus = status;
        record.processmessage = message;
        record.plcresult = plcresult;
        await db.Updateable(record)
            .UpdateColumns(x => new
            {
                x.processstatus, x.processmessage, x.retrycount, x.plcresult,
                x.wmsconfirmedquantity, x.wmsremainingquantity
            })
            .Where(x => x.id == record.id).ExecuteCommandAsync();
    }

    // WMS 数量按整数箱数返回，超过 int 范围时视为无效。
    private static int? ToNullableInt(decimal? value)
        => value is { } v && v >= int.MinValue && v <= int.MaxValue ? decimal.ToInt32(decimal.Truncate(v)) : null;
}
