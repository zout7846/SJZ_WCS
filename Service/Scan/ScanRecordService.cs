using Interface.Logs;
using Interface.PLC;
using Interface.Scan;
using Interface.Scheduling;
using Model.Dtos;
using Model.Entities;
using Model.Logs;
using Model.PLC;
using Model.Tasks;
using Service.Protocol;
using Service.Tasks;
using SqlSugar;

namespace Service.Scan
{
    /// <summary>
    /// 处理视觉扫码上报。
    /// 主要顺序是先校验并保存记录，再根据 OK/NG 状态联系 WMS 或回写 PLC。
    /// 人工补发只处理 WMS 库存请求，不回写 PLC。
    /// </summary>
    public class ScanRecordService : IScanRecordService
    {
        // 接口返回码使用对应的 HTTP 状态码，便于视觉端根据 code 判断处理结果。
        private const int CodeSuccess = 200;
        private const int CodeBadRequest = 400;
        private const int CodeSystemError = 500;
        private const int CodePending = 503;

        private readonly ISqlSugarClient _db;
        private readonly ILogService _logService;
        private readonly IPlcService _plc;
        private readonly Plc1Business _plc1;
        private readonly IWmsTaskClient _wms;

        // 同一站群一次只处理一条扫码业务，避免并发请求同时读写该站群的 PLC 扫码点位。
        // 61～67 各对应数组中的一个锁，例如站群 61 使用下标 0。
        private readonly SemaphoreSlim[] _stationLocks = new SemaphoreSlim[7];

        public ScanRecordService(ISqlSugarClient db, ILogService logService, IPlcService plc, Plc1Business plc1,
            IWmsTaskClient wms)
        {
            _db = db;
            _logService = logService;
            _plc = plc;
            _plc1 = plc1;
            _wms = wms;
            for (int i = 0; i < _stationLocks.Length; i++)
            {
                _stationLocks[i] = new SemaphoreSlim(1, 1);
            }
        }

        public async Task<ScanReportResult> CheckConnectionAsync(int stationGroup, CancellationToken cancellationToken)
        {
            // 先确认站群对应的 PLC、连接、心跳和 DB500 配置，再读取该站群的扫码收到标志。
            ScanReportResult result = GetConnection(stationGroup, out string plcCode, out int offset);
            if (!result.Success)
            {
                return result;
            }

            PlcReadResult read = await ReadFlagAsync(plcCode, offset, cancellationToken);
            if (!read.Success || read.Data.Length != 2)
            {
                return Fail(502, plcCode + " 读取扫码收到标志失败：" + read.ErrorMessage);
            }

            return result;
        }

        public async Task<ScanReportResult> ReportAsync(ScanReportRequest request, string sourceIp,
            CancellationToken cancellationToken = default)
        {
            string? validationError = ValidateRequest(request, false);
            if (validationError != null)
            {
                return Fail(CodeBadRequest, validationError);
            }

            // 先落库，再执行 WMS/PLC 交互。这样后续外部设备失败时仍有 recordId 可追踪和补发。
            ScanRecord record = CreateRecord(request, sourceIp);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.stationgroup is 61 or 62)
                {
                    // 两条线可并行上报。每次请求独立取连接和新记录主键。
                    using ISqlSugarClient db = _db.CopyNew();
                    await MatchPlc1TaskAsync(db, record, request.TaskNo?.Trim());
                    record.id = await db.Insertable(record).ExecuteReturnBigIdentityAsync();
                    bool matched = record.taskid.HasValue;
                    return CreateResult(record, matched, matched ? CodeSuccess : 409, record.processmessage!);
                }
                record.id = await _db.Insertable(record).ExecuteReturnBigIdentityAsync();
                return await ProcessByStationAsync(record, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return LogAndFail(record.internalcode, "POST /api/scan/report", "扫码上报处理失败", exception);
            }
        }

        private static async Task MatchPlc1TaskAsync(ISqlSugarClient db, ScanRecord record, string? taskNo)
        {
            record.processstatus = "待关联";
            // V1.6 只提供站群。本站群唯一占用拆垛流程的任务决定当前托盘。
            List<TaskInfo> owners = await Plc1Business.ActiveDestacks(db, record.stationgroup!.Value).Take(2).ToListAsync();
            if (owners.Count != 1)
            {
                record.processmessage = "本站群没有唯一的当前拆垛任务";
                return;
            }

            TaskInfo owner = owners[0];
            if ((owner.flowstep != 9 && owner.flowstep != 91 && owner.flowstep != 92)
                || owner.destackingstartedat == null || owner.destackingstartedat > record.receivedat
                || owner.inspectionresult != 0 || string.IsNullOrWhiteSpace(owner.palletno))
            {
                record.processmessage = "本站群当前拆垛任务暂未接收视觉上报";
                return;
            }

            bool taskMatches = string.IsNullOrEmpty(taskNo) || string.Equals(owner.taskno, taskNo, StringComparison.Ordinal);
            if (!taskMatches && owner.businesstype == PlcTaskBusiness.DestackInspection && owner.parenttaskid > 0)
            {
                // 视觉仍可随报文传入盘任务号，新记录实际归属本托盘的拆垛检验。
                TaskInfo? arrival = await db.Queryable<TaskInfo>().InSingleAsync(owner.parenttaskid);
                taskMatches = arrival != null && string.Equals(arrival.taskno, taskNo, StringComparison.Ordinal);
            }

            if (!taskMatches && !string.IsNullOrEmpty(taskNo) && !string.IsNullOrEmpty(owner.palletno)
                && string.Equals(owner.palletno, record.palletno, StringComparison.Ordinal))
            {
                // 父入盘任务可能已被清理；本站群只有唯一当前任务且托盘一致时按实物关联，
                // 不因前置任务链缺失拒收视觉上报。
                taskMatches = true;
            }

            if ((record.palletno != null && !string.Equals(owner.palletno, record.palletno, StringComparison.Ordinal)) || !taskMatches)
            {
                record.processmessage = "视觉上报的托盘号或任务号与本站群当前拆垛任务不符";
                return;
            }

            record.taskid = owner.id;
            record.palletno = owner.palletno;
            record.processstatus = "待处理";
            record.processmessage = "等待PLC1任务汇总";
        }

        public async Task<ScanReportResult> ResendAsync(long recordId, ScanReportRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request is ScanResendRequest outbound && (outbound.WmsTaskId.HasValue || outbound.RequestId != null))
            {
                return await ReportOutboundFromScanAsync(recordId, outbound, cancellationToken);
            }

            string? validationError = ValidateRequest(request, true);
            if (validationError != null)
            {
                return Fail(CodeBadRequest, validationError);
            }

            ScanRecord? record = await _db.Queryable<ScanRecord>().FirstAsync(x => x.id == recordId);
            if (record == null)
            {
                return Fail(404, "未找到扫码记录：" + recordId);
            }

            if (record.stationgroup != request.StationGroup)
                return CreateResult(record, false, 409, "扫码补录须使用原记录的站群");

            if (record.stationgroup is 61 or 62)
            {
                try
                {
                    ApplyRequest(record, request);
                    await _plc1.CorrectDestackScanAsync(record, cancellationToken);
                    return CreateResult(record, true, CodeSuccess, record.processmessage!);
                }
                catch (InvalidOperationException exception)
                {
                    return CreateResult(record, false, 409, exception.Message);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    return LogAndFail(record.internalcode, "POST /api/scan/records/" + recordId + "/resend",
                        "一期扫码人工补录失败", exception);
                }
            }

            ApplyRequest(record, request);
            record.processstatus = "待转发";
            record.processmessage = "人工补发，等待WMS处理";

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _db.Updateable(record).ExecuteCommandAsync();
                return await ProcessResendAsync(record, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return LogAndFail(record.internalcode, "POST /api/scan/records/" + recordId + "/resend",
                    "扫码人工补发失败", exception);
            }
        }

        private async Task<ScanReportResult> ReportOutboundFromScanAsync(long recordId, ScanResendRequest request,
            CancellationToken token)
        {
            if (request.WmsTaskId is not > 0)
                return Fail(CodeBadRequest, "请填写 WMS 出库任务 ID");
            if (string.IsNullOrWhiteSpace(request.RequestId))
                return Fail(CodeBadRequest, "请填写 WMS 请求流水号");

            using ISqlSugarClient db = _db.CopyNew();
            ScanRecord? record = await db.Queryable<ScanRecord>().InSingleAsync(recordId);
            if (record == null)
                return Fail(404, "未找到扫码记录：" + recordId);

            string palletNo = (request.PalletNo ?? record.palletno)?.Trim() ?? "";
            string? code = (request.TraceCode ?? record.tracecode)?.Trim();
            if (palletNo is "" or "0" || string.IsNullOrEmpty(code) || code == "0")
                return CreateResult(record, false, CodeBadRequest, "请填写托盘号和有效的产品追溯码");

            // 原始扫码记录继续供 PLC1 汇总；手工回传以请求流水号在 WMS 去重。
            var report = new WmsOutboundReportRequest(request.RequestId.Trim(), request.WmsTaskId.Value, palletNo,
                RegulatoryCode: code, Workstation: request.Workstation?.Trim());
            try
            {
                WmsOperationReceipt? receipt = await _wms.ReportOutboundAsync(report, token);
                return receipt == null
                    ? CreateResult(record, false, CodePending, "未收到 WMS 有效回执，请保留原请求流水号重试")
                    : CreateResult(record, true, CodeSuccess, "WMS 已确认扫码实绩，流水号 " + report.RequestId);
            }
            catch (ArgumentException exception)
            {
                return CreateResult(record, false, CodeBadRequest, exception.Message);
            }
            catch (WmsReportRejectedException exception)
            {
                return CreateResult(record, false, 422, exception.Message);
            }
            catch (IOException exception)
            {
                return CreateResult(record, false, 502, exception.Message + "。请使用原请求流水号重试");
            }
            catch (InvalidOperationException exception)
            {
                return CreateResult(record, false, 502, exception.Message);
            }
        }

        private async Task<ScanReportResult> ProcessByStationAsync(ScanRecord record,
            CancellationToken cancellationToken)
        {
            int stationGroup = record.stationgroup ?? 61;
            SemaphoreSlim stationLock = _stationLocks[stationGroup - 61];

            // 同一个站群串行处理。不同站群使用不同锁，因此某一侧等待 PLC 时不会锁住其他站群。
            await stationLock.WaitAsync(cancellationToken);
            try
            {
                return await ProcessAsync(record, cancellationToken);
            }
            finally
            {
                stationLock.Release();
            }
        }

        private async Task<ScanReportResult> ProcessAsync(ScanRecord record, CancellationToken cancellationToken)
        {
            bool isRecognitionNg = record.recognitionstatus == "NG";
            bool wmsPassed = false;

            // 默认按不合格值处理。只有识别为 OK 且 WMS 返回成功，才改为 PLC 合格值 1。
            short plcResult = 2;

            if (!isRecognitionNg)
            {
                // OK 必须先请求 WMS。WMS 成功后 PLC 收到合格值，WMS 失败后 PLC 收到不合格值。
                bool? wmsResponse = await ForwardToWmsAsync(BuildRequest(record), cancellationToken);
                if (!wmsResponse.HasValue)
                {
                    // null 表示 WMS 接口尚未实现，记录保持待转发，本次不向 PLC 写任何数据。
                    record.processstatus = "待转发";
                    record.processmessage = "WMS销箱库存接口尚未对接，扫码信息已保存，PLC未写入";
                    await SaveProcessStatusAsync(record);
                    return CreateResult(record, false, CodePending, record.processmessage);
                }

                wmsPassed = wmsResponse.Value;
                if (wmsPassed)
                {
                    // WMS 已确认销箱成功，PLC 扫码结果应写为合格。
                    plcResult = 1;
                }
            }

            // NG 不请求 WMS，直接使用默认的不合格值；OK 则使用上面得到的 WMS 处理结果。
            ScanReportResult plcWrite = await WritePlcResultAsync(record, plcResult, cancellationToken);
            if (!plcWrite.Success)
            {
                return plcWrite;
            }

            if (isRecognitionNg)
            {
                record.processstatus = "处理完成";
                record.processmessage = "视觉识别不合格，PLC已收到不合格结果";
            }
            else if (wmsPassed)
            {
                record.processstatus = "处理完成";
                record.processmessage = "WMS处理成功，PLC已收到合格结果";
            }
            else
            {
                record.processstatus = "WMS拒绝";
                record.processmessage = "WMS处理失败，PLC已收到不合格结果";
            }

            await SaveProcessStatusAsync(record);

            bool success = isRecognitionNg || wmsPassed;
            int code = success ? CodeSuccess : 422;
            return CreateResult(record, success, code, record.processmessage);
        }

        private async Task<ScanReportResult> ProcessResendAsync(ScanRecord record,
            CancellationToken cancellationToken)
        {
            int stationGroup = record.stationgroup ?? 61;
            SemaphoreSlim stationLock = _stationLocks[stationGroup - 61];

            // 人工补发只与 WMS 交互，不调用 WritePlcResultAsync，也不会修改 PLC 点位。
            await stationLock.WaitAsync(cancellationToken);
            try
            {
                bool? wmsSuccess = await ForwardToWmsAsync(BuildRequest(record), cancellationToken);
                if (!wmsSuccess.HasValue)
                {
                    record.processstatus = "待转发";
                    record.processmessage = "WMS销箱库存接口尚未对接，人工补发已保存，未向PLC写入";
                    await SaveProcessStatusAsync(record);
                    return CreateResult(record, false, CodePending, record.processmessage);
                }

                if (wmsSuccess.Value)
                {
                    record.processstatus = "销箱完成";
                    record.processmessage = "人工补发WMS销箱成功，未向PLC写入";
                }
                else
                {
                    record.processstatus = "WMS拒绝";
                    record.processmessage = "人工补发WMS销箱失败，未向PLC写入";
                }

                await SaveProcessStatusAsync(record);
                int code = wmsSuccess.Value ? CodeSuccess : 422;
                return CreateResult(record, wmsSuccess.Value, code, record.processmessage);
            }
            finally
            {
                stationLock.Release();
            }
        }

        private async Task<ScanReportResult> WritePlcResultAsync(ScanRecord record, short result,
            CancellationToken cancellationToken)
        {
            // 从站群编号确定 PLC、DB500 写入地址，并确认 PLC 会话和 DB 心跳正常。
            ScanReportResult connection = GetConnection(record.stationgroup ?? 0, out string plcCode,
                out int offset);
            if (!connection.Success)
            {
                return await SaveProcessFailureAsync(record, connection.Code, connection.Message);
            }

            // 收到标志位于结果之后两个字节。
            // 标志非 0 代表 PLC 尚未处理完上一条结果，不能覆盖正在处理的数据。
            PlcReadResult flag = await ReadFlagAsync(plcCode, offset, cancellationToken);
            if (!flag.Success || flag.Data.Length != 2)
            {
                return await SaveProcessFailureAsync(record, 502,
                    plcCode + " 读取扫码收到标志失败：" + flag.ErrorMessage);
            }
            if (S7Codec.ReadInt16(flag.Data, 0) != 0)
            {
                return await SaveProcessFailureAsync(record, 409,
                    "PLC正在处理上一条扫码结果，请等待收到标志清零");
            }

            // 按 PLC 握手顺序分两次写：先写合格/不合格 Int，再单独把收到标志置 1。
            // PLC 以收到标志作为新扫码结果的通知，因此必须让该标志最后变化。
            byte[] resultData = new byte[2];
            S7Codec.WriteInt16(resultData, 0, result);
            PlcWriteResult resultWrite = await _plc.WriteDbAsync(
                plcCode, 500, offset, resultData, cancellationToken);
            if (!resultWrite.Success)
            {
                // 判定值写入失败时不置收到标志，避免 PLC 读取到不完整或旧数据。
                return await SaveProcessFailureAsync(record, 502,
                    plcCode + " 写入扫码判定值失败：" + resultWrite.ErrorMessage);
            }

            byte[] flagData = new byte[2];
            S7Codec.WriteInt16(flagData, 0, 1);
            PlcWriteResult flagWrite = await _plc.WriteDbAsync(
                plcCode, 500, offset + 2, flagData, cancellationToken);
            if (!flagWrite.Success)
            {
                // 判定值已写入但收到标志写入失败，PLC 不会收到本次新数据通知。
                return await SaveProcessFailureAsync(record, 502,
                    plcCode + " 写入扫码收到标志失败：" + flagWrite.ErrorMessage);
            }

            return CreateResult(record, true, CodeSuccess, "PLC已收到扫码结果");
        }

        private async Task SaveProcessStatusAsync(ScanRecord record)
        {
            await _db.Updateable(record).UpdateColumns(x => new { x.processstatus, x.processmessage })
                .Where(x => x.id == record.id).ExecuteCommandAsync();
        }

        private static ScanReportResult CreateResult(ScanRecord record, bool success, int code, string message)
        {
            return new ScanReportResult
            {
                Success = success,
                Code = code,
                Message = message,
                Count = 1,
                ReceivedAt = record.receivedat,
                RecordId = record.id
            };
        }

        /// <summary>
        /// WMS 销箱库存接口的接入位置。
        /// 当前尚未对接，返回 null 表示“待转发”，OK 上报不会因此触发 PLC 写入。
        /// 接口接通后，在此发送七个扫码字段；WMS 成功返回 true，失败返回 false。
        /// </summary>
        private Task<bool?> ForwardToWmsAsync(ScanReportRequest request, CancellationToken cancellationToken)
        {
            return Task.FromResult<bool?>(null);
        }

        private static ScanReportRequest BuildRequest(ScanRecord record)
        {
            return new ScanReportRequest
            {
                StationGroup = record.stationgroup ?? 0,
                RecognitionStatus = record.recognitionstatus ?? "",
                ProductionDate = record.productiondate,
                ProductBatchNo = record.productbatchno,
                ExpiryDate = record.expirydate,
                TraceCode = record.tracecode,
                InternalCode = record.internalcode
            };
        }

        private async Task<ScanReportResult> SaveProcessFailureAsync(ScanRecord record, int code, string message)
        {
            // 把 PLC 失败状态写回扫码记录，前端可通过记录详情看到失败原因并安排人工处理。
            record.processstatus = "PLC回写失败";
            record.processmessage = message;
            await _db.Updateable(record).UpdateColumns(x => new { x.processstatus, x.processmessage })
                .Where(x => x.id == record.id).ExecuteCommandAsync();
            return new ScanReportResult
            {
                Success = false,
                Code = code,
                Message = message,
                RecordId = record.id,
                ReceivedAt = record.receivedat
            };
        }

        private ScanReportResult GetConnection(int group, out string plcCode, out int offset)
        {
            plcCode = "";

            // 2026-12-04 起四台 PLC 扫码区偏移一致：第一组 242，第二组 246。
            offset = group % 2 == 0 ? 246 : 242;
            if (group < 61 || group > 67)
            {
                return Fail(CodeBadRequest, "stationGroup 必须为 61～67");
            }

            // 61/62 属于 PLC1，63/64 属于 PLC2，65/66 属于 PLC3，67 属于 PLC4。
            plcCode = TaskGroupHelper.GetPlccode(TaskGroupHelper.GetGroupByStation(group * 100));
            PlcConfig? config = _plc.GetConfig(plcCode);
            PlcStatus? status = _plc.GetStatus(plcCode);

            // 即使 TCP/S7 会话仍显示连接，只要 DB 心跳未确认正常，就不允许下发业务数据。
            if (config == null || config.WriteDbNumber != 500 || status == null
                || !status.IsConnected || !status.HeartbeatHealthy)
            {
                return Fail(CodePending, plcCode + " 的 DB500 通信未就绪");
            }

            return new ScanReportResult { Success = true, Code = CodeSuccess, Message = "ok" };
        }

        private Task<PlcReadResult> ReadFlagAsync(string plcCode, int offset, CancellationToken cancellationToken)
        {
            // 收到标志是 Int，占 2 字节，地址紧跟在扫码结果 Int 后面。
            int db = _plc.GetConfig(plcCode)?.WriteDbNumber ?? 500;
            return _plc.ReadDbAsync(plcCode, db, offset + 2, 2, cancellationToken, false);
        }

        private static ScanRecord CreateRecord(ScanReportRequest request, string sourceIp)
        {
            ScanRecord record = new ScanRecord();
            ApplyRequest(record, request);
            string? palletNo = request.PalletNo?.Trim();
            record.palletno = string.IsNullOrEmpty(palletNo) || palletNo == "0" ? null : palletNo;
            record.sourceip = sourceIp;
            record.receivedat = DateTime.Now;
            record.processstatus = "待处理";
            record.processmessage = "扫码信息已保存，等待业务处理";
            return record;
        }

        private static void ApplyRequest(ScanRecord record, ScanReportRequest request)
        {
            record.stationgroup = request.StationGroup;
            record.recognitionstatus = request.RecognitionStatus.Trim().ToUpperInvariant();
            record.productiondate = request.ProductionDate!.Trim();
            record.productbatchno = request.ProductBatchNo!.Trim();
            record.expirydate = request.ExpiryDate!.Trim();
            record.tracecode = request.TraceCode!.Trim();
            record.internalcode = request.InternalCode!.Trim();
        }

        private static string? ValidateRequest(ScanReportRequest request, bool manualResend)
        {
            // V1.6 的七个字段均需提供。箱级识别缺失值用字符串 0，人工补发需由人员补齐。
            if (request.StationGroup < 61 || request.StationGroup > 67)
            {
                return "stationGroup 必须为 61～67";
            }
            if (!manualResend && request.PalletNo?.Trim().Length > 10)
            {
                return "palletNo 长度不能超过 10 个字符";
            }
            if (string.IsNullOrWhiteSpace(request.RecognitionStatus))
            {
                return "recognitionStatus 不能为空";
            }
            string status = request.RecognitionStatus.Trim().ToUpperInvariant();
            if (status != "OK" && status != "NG")
            {
                return "recognitionStatus 必须为 OK 或 NG";
            }
            string missingValueMessage = " 不能为空，未识别时请传字符串 0";
            if (manualResend)
            {
                missingValueMessage = " 不能为空，人工补发时请人工补齐";
            }

            if (string.IsNullOrWhiteSpace(request.ProductionDate))
            {
                return "productionDate" + missingValueMessage;
            }
            if (string.IsNullOrWhiteSpace(request.ProductBatchNo))
            {
                return "productBatchNo" + missingValueMessage;
            }
            if (string.IsNullOrWhiteSpace(request.ExpiryDate))
            {
                return "expiryDate" + missingValueMessage;
            }
            if (string.IsNullOrWhiteSpace(request.TraceCode))
            {
                return "traceCode" + missingValueMessage;
            }
            if (string.IsNullOrWhiteSpace(request.InternalCode))
            {
                return "internalCode" + missingValueMessage;
            }
            return null;
        }

        private ScanReportResult LogAndFail(string target, string action, string message, Exception exception)
        {
            _logService.WriteException(LogCategory.System, LogRiskLevel.High, "扫码上报",
                action, message, exception, target: target);
            return Fail(CodeSystemError, "服务内部异常，请稍后重试");
        }

        private static ScanReportResult Fail(int code, string message)
        {
            return new ScanReportResult { Success = false, Code = code, Message = message };
        }
    }
}
