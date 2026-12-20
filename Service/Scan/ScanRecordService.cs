using Interface.Logs;
using Interface.PLC;
using Interface.Scan;
using Interface.Scheduling;
using Microsoft.Extensions.Configuration;
using Model.Dtos;
using Model.Entities;
using Model.Logs;
using Model.PLC;
using Model.Tasks;
using Service.Protocol;
using Service.Tasks;
using SqlSugar;
using System.Globalization;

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
        // WMS 未在同步等待时间内返回，扫码端先收到待确认，PLC 结果由后台继续等待。
        private const int CodeWmsPending = 202;

        // 扫码记录来源：视觉上报、扫码枪补发 NG、扫码枪漏扫上传。
        private const string SourceVision = "视觉";
        private const string SourceGunResend = "扫码枪补发";
        private const string SourceGunUpload = "扫码枪上传";

        private readonly ISqlSugarClient _db;
        private readonly ILogService _logService;
        private readonly IPlcService _plc;
        private readonly Plc1Business _plc1;
        private readonly IWmsTaskClient _wms;
        private readonly IConfiguration _configuration;

        // 同一站群一次只处理一条扫码业务，避免并发请求同时读写该站群的 PLC 扫码点位。
        // 61～67 各对应数组中的一个锁，例如站群 61 使用下标 0。
        private readonly SemaphoreSlim[] _stationLocks = new SemaphoreSlim[7];
        // PLC 扫码结果槽位是单槽位，所有写结果操作串行化，避免并发覆盖。
        private readonly SemaphoreSlim _plcWriteLock = new SemaphoreSlim(1, 1);

        public ScanRecordService(ISqlSugarClient db, ILogService logService, IPlcService plc, Plc1Business plc1,
            IWmsTaskClient wms, IConfiguration configuration)
        {
            _db = db;
            _logService = logService;
            _plc = plc;
            _plc1 = plc1;
            _wms = wms;
            _configuration = configuration;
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
                    // 两条线可并行上报；同一条线的判重和落库放在同一把锁内，避免并发重试各插一条。
                    using ISqlSugarClient db = _db.CopyNew();
                    SemaphoreSlim stationLock = _stationLocks[record.stationgroup.Value - 61];
                    TaskInfo? owner;
                    // 命中上一托未上报缺口时复用原记录，不能新增记录也不能重复计数。
                    bool pairedScan = false;
                    await stationLock.WaitAsync(cancellationToken);
                    try
                    {
                        owner = await MatchPlc1TaskAsync(db, record, request.TaskNo?.Trim());
                        if (owner != null)
                        {
                            // 视觉超时重试会再次上报同一箱。同任务链内箱码/监管码相同的记录不再计数、不再发WMS。
                            ScanRecord? duplicate = await FindTaskDuplicateAsync(db, owner, record);
                            if (duplicate != null)
                            {
                                // 重试只在原记录上累加次数，不新增扫码记录；返回消息带出累计次数。
                                int retry = duplicate.retrycount + 1;
                                await db.Updateable<ScanRecord>().SetColumns(x => x.retrycount == retry)
                                    .Where(x => x.id == duplicate.id).ExecuteCommandAsync();
                                duplicate.retrycount = retry;
                                // 首条仍在发送 WMS，提示视觉稍后重试；完成后同一箱码按重复上报返回。
                                if (duplicate.processstatus is "处理中" or "待WMS确认" or "待重发" or "补录待WMS")
                                {
                                    return new ScanReportResult
                                    {
                                        Success = false,
                                        Code = CodePending,
                                        Message = "同一箱码正在处理，请稍后重试（第 " + retry + " 次）",
                                        Count = 0,
                                        Duplicate = true,
                                        ReceivedAt = duplicate.receivedat,
                                        RecordId = duplicate.id
                                    };
                                }
                                return CreateDuplicateResult(duplicate);
                            }
                        }
                        // 同一个箱码/监管码只保留一条记录：换托、跨任务或任务已结束时重复上报都不再新增记录。
                        ScanRecord? repeated = await FindRepeatedScanAsync(db, record);
                        if (repeated != null)
                        {
                            int retry = repeated.retrycount + 1;
                            await db.Updateable<ScanRecord>().SetColumns(x => x.retrycount == retry)
                                .Where(x => x.id == repeated.id).ExecuteCommandAsync();
                            repeated.retrycount = retry;
                            return CreateDuplicateResult(repeated);
                        }
                        // 上一托已扫满但 WMS 未确认完时，新扫码只能留在上一托：有未上报的 NG 缺口就覆盖原记录补录，
                        // 没有缺口则只留痕不计数；绝不能再绑定到下一托（下一托此时还在等上一托结单）。
                        if (owner != null)
                        {
                            (ScanRecord? gap, bool uncounted, string message) =
                                await HandleOverflowScanAsync(db, record, owner);
                            if (gap != null)
                            {
                                record = gap;
                                pairedScan = true;
                            }
                            else if (uncounted)
                            {
                                record.taskid = null;
                                record.processstatus = "待人工核对";
                                record.processmessage = message;
                                record.id = await db.Insertable(record).ExecuteReturnBigIdentityAsync();
                                return CreateResult(record, true, CodeSuccess, record.processmessage);
                            }
                        }
                        // 插记录与计数必须同一事务提交：否则按记录重算已扫数的轮询会先读到新记录、
                        // 后读到累加，把台账多算一箱，后续真实箱子被“已扫满”挡住无法入账。
                        // 命中缺口记录时 HandleOverflowScanAsync 已把内容更新入库，这里绝不能再插一条：
                        // 重复记录会让原记录停在“处理中”，后台一直认为本站群有未决扫码，后续 PLC 结果全部无法下发。
                        bool countScan = owner != null && !pairedScan;
                        if (!pairedScan)
                        {
                            await db.Ado.BeginTranAsync();
                            try
                            {
                                record.id = await db.Insertable(record).ExecuteReturnBigIdentityAsync();
                                if (countScan)
                                    await CountScanAsync(db, owner!, cancellationToken);
                                await db.Ado.CommitTranAsync();
                            }
                            catch
                            {
                                await db.Ado.RollbackTranAsync();
                                throw;
                            }
                        }
                    }
                    finally
                    {
                        stationLock.Release();
                    }
                    if (owner == null)
                    {
                        // 没有活动拆垛任务时托盘可能已离开拆垛位：扫码照常记录（OK 继续上报WMS），
                        // 但不向PLC下发结果，避免把迟到结果写进下一托的扫码反馈区。
                        bool hasActiveOwner = await Plc1Business.ScanOwners(db, record.stationgroup!.Value)
                            .AnyAsync();
                        if (!hasActiveOwner)
                        {
                            bool lateRecognized = record.recognitionstatus == "OK";
                            bool lateCodeUsable = !string.IsNullOrWhiteSpace(record.tracecode)
                                && record.tracecode != "0" && record.tracecode.Length <= 128;
                            record.processstatus = lateRecognized && lateCodeUsable ? "待上报" : "不合格";
                            record.processmessage = "本站群没有活动拆垛任务"
                                + (string.IsNullOrWhiteSpace(record.palletno) ? "" : "，已关联托盘 " + record.palletno)
                                + "，未向PLC下发结果"
                                + (lateRecognized && lateCodeUsable ? "，等待上报WMS" : "");
                            await SaveProcessStatusAsync(record);
                            return CreateResult(record, true, CodeSuccess, record.processmessage);
                        }
                        // 仍有活动任务但未匹配到本箱归属时，视觉本身判 NG 的箱子仍要向 PLC 下发不合格，
                        // 避免 PLC 等不到本箱结果、箱子无法分流。
                        bool recognized = record.recognitionstatus == "OK";
                        bool codeUsable = !string.IsNullOrWhiteSpace(record.tracecode)
                            && record.tracecode != "0" && record.tracecode.Length <= 128;
                        if (!recognized || !codeUsable)
                        {
                            ScanReportResult plc = await WritePlcResultAsync(record, 2, cancellationToken);
                            if (plc.Success)
                            {
                                record.processstatus = "不合格";
                                record.processmessage = "本站群没有活动拆垛任务"
                                    + (string.IsNullOrWhiteSpace(record.palletno) ? "" : "，已关联托盘 " + record.palletno)
                                    + "，已向PLC下发不合格结果";
                                await SaveProcessStatusAsync(record);
                                return CreateResult(record, true, CodeSuccess, record.processmessage);
                            }
                            return plc;
                        }
                        return CreateResult(record, false, 409, record.processmessage!);
                    }
                    // 已结单或异常结案的托盘仍可能有在途箱：迟到扫码照常计数并上报 WMS，但不再写 PLC。
                    // flowstep 93/94 正在发布/等待PLC接收检验结果，扫码区被检验结果占用，迟到的箱子也不能回写。
                    bool allowPlc = owner.status is not (8 or 9) && owner.flowstep is not (93 or 94);
                    return await ProcessMatchedScanAsync(db, record, owner, request.MissingScan, allowPlc,
                        cancellationToken, false);
                }
                record.id = await _db.Insertable(record).ExecuteReturnBigIdentityAsync();
                return await ProcessByStationAsync(record, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return LogAndFail(record.internalcode, "POST /api/scan/report", "扫码上报处理失败", exception);
            }
        }

        private async Task<TaskInfo?> MatchPlc1TaskAsync(ISqlSugarClient db, ScanRecord record, string? taskNo)
        {
            record.processstatus = "待关联";

            // 先按 destackquantity 台账绑定：同站群按建单顺序，最早一托未完成 WMS 上报的托盘优先，
            // 上一托没上报完成前不会绑到下一托。
            DestackQuantityRecord? ledger = await FindLedgerOwnerAsync(db, record.stationgroup!.Value);
            if (ledger != null)
            {
                record.palletno = ledger.palletno;
                // 任务可能已暂停或停在检验不合格待处理，但台账尚未上报成功，仍按台账继续关联处理。
                TaskInfo? ledgerTask = await FindLedgerTaskAsync(db, ledger, ledger.palletno);
                if (ledgerTask != null)
                {
                    record.taskid = ledgerTask.id;
                    record.processstatus = "处理中";
                    record.processmessage = "已按拆垛数量台账关联托盘 " + record.palletno;
                    return ledgerTask;
                }
                // 台账任务已结束：保留台账托盘归属，不再把本箱错配给其他托盘的任务。
                record.taskid = ledger.taskid > 0 ? ledger.taskid : null;
                record.processmessage = "拆垛任务已结束，已按台账默认关联托盘 " + record.palletno;
                return null;
            }

            // 台账没有待扫码托盘时，再按本站群活动任务绑定：任务号优先，其次托盘号，最后按顺序兜底。
            List<TaskInfo> owners = await Plc1Business.ScanOwners(db, record.stationgroup.Value).Take(4).ToListAsync();
            if (owners.Count == 0)
            {
                record.processmessage = "本站群没有当前拆垛任务";
                return null;
            }

            // 优先按报文任务号归属；视觉可能仍传父入盘任务号，这里一并核对。
            TaskInfo? owner = null;
            if (!string.IsNullOrEmpty(taskNo))
            {
                owner = owners.FirstOrDefault(x => string.Equals(x.taskno, taskNo, StringComparison.Ordinal));
                if (owner == null)
                {
                    foreach (TaskInfo candidate in owners)
                    {
                        if (candidate.businesstype != PlcTaskBusiness.DestackInspection || candidate.parenttaskid <= 0)
                            continue;
                        TaskInfo? arrival = await db.Queryable<TaskInfo>().InSingleAsync(candidate.parenttaskid);
                        if (arrival != null && string.Equals(arrival.taskno, taskNo, StringComparison.Ordinal))
                        {
                            owner = candidate;
                            break;
                        }
                    }
                }
            }

            // 报文托盘号与在场任务一致时按托盘归属。
            if (owner == null && !string.IsNullOrWhiteSpace(record.palletno))
            {
                owner = owners.Where(x => string.Equals(x.palletno, record.palletno, StringComparison.Ordinal))
                    .OrderBy(x => x.id).FirstOrDefault();
            }

            // 没有报文归属时按拆垛先后顺序兜底，保证滞后扫码仍能记录。
            bool byOrder = false;
            if (owner == null)
            {
                owner = owners.OrderBy(x => x.id).FirstOrDefault(NeedsScan) ?? owners.OrderBy(x => x.id).First();
                byOrder = true;
            }

            if (owner.inspectionresult != 0 || string.IsNullOrWhiteSpace(owner.palletno))
            {
                record.processmessage = "本站群当前拆垛任务暂未接收视觉上报";
                return null;
            }

            record.taskid = owner.id;
            if (byOrder && !string.IsNullOrWhiteSpace(record.palletno)
                && !string.Equals(owner.palletno, record.palletno, StringComparison.Ordinal))
                record.processmessage = "按拆垛顺序归属托盘 " + owner.palletno + "（报文托盘 " + record.palletno + "）";
            else
                record.processmessage = "已关联当前拆垛任务";
            record.palletno = owner.palletno;
            record.processstatus = "处理中";
            return owner;
        }

        /// <summary>
        /// 按扫码站群查找台账默认托盘：只认正在拆垛的托盘（拆垛检验任务未结单且已开始拆垛）。
        /// 旧托盘即使台账未上报完成也不再吸附后续扫码（例如已强制结束的 706341），
        /// 避免上一托的历史缺口把当前托的箱子全部抢走。
        /// 同时存在多个未结单任务时，按台账建单顺序取最早一托。
        /// </summary>
        private static async Task<DestackQuantityRecord?> FindLedgerOwnerAsync(ISqlSugarClient db, int stationGroup)
        {
            int groupStart = stationGroup * 100;
            List<DestackQuantityRecord> rows = await db.Queryable<DestackQuantityRecord>()
                .Where(x => x.stationno >= groupStart && x.stationno < groupStart + 100
                    && x.wmsreportsuccess == 0 && x.scanlocked == 0)
                .OrderBy(x => x.id)
                .ToListAsync();
            foreach (DestackQuantityRecord row in rows)
            {
                if (row.taskid <= 0) continue;
                TaskInfo? task = await db.Queryable<TaskInfo>().InSingleAsync(row.taskid);
                if (task == null || task.businesstype != PlcTaskBusiness.DestackInspection
                    || task.status is 8 or 9 || string.IsNullOrWhiteSpace(task.palletno)
                    || !string.Equals(task.palletno, row.palletno, StringComparison.Ordinal))
                    continue;
                // flowstep=9 表示还在等上一托结单，尚未开始拆垛，不能接收扫码；
                // 93/94 为检验结果发布/等待PLC接收，属于本托收尾阶段，迟到的箱子仍应归属本托。
                if (task.flowstep is not (91 or 92 or 93 or 94 or 95 or 96 or 97)) continue;
                return row;
            }
            return null;
        }

        /// <summary>
        /// 当前托盘已扫满计划但 WMS 仍未确认完成时的新扫码处理：
        /// 有未上报的 NG 缺口就覆盖该记录（补录，不新增记录、不重复计数）；
        /// 没有缺口则只留痕不计数，交人工核对，避免本箱串到下一托。
        /// </summary>
        private static async Task<(ScanRecord? Gap, bool Uncounted, string Message)> HandleOverflowScanAsync(
            ISqlSugarClient db, ScanRecord record, TaskInfo owner)
        {
            DestackQuantityRecord? ledger = await DestackQuantityStore.GetAsync(db, owner.palletno);
            if (ledger == null || ledger.wmsreportsuccess == 1) return (null, false, "");
            int target = ledger.planquantity > 0 ? ledger.planquantity : ledger.plcdestackedquantity;
            if (target <= 0 || ledger.scannedquantity < target) return (null, false, "");

            bool recognized = record.recognitionstatus == "OK";
            bool codeUsable = !string.IsNullOrWhiteSpace(record.tracecode)
                && record.tracecode != "0" && record.tracecode.Length <= 128;
            if (!recognized || !codeUsable)
                return (null, true, "托盘 " + ledger.palletno + " 已扫满计划但WMS未确认完成（确认"
                    + (ledger.wmsconfirmedquantity ?? 0) + "/" + ledger.planquantity + "，剩余"
                    + (ledger.wmsremainingquantity?.ToString() ?? "未知") + "），本箱不合格且无有效监管码，未计数，请人工核对");

            ScanRecord? gap = await db.Queryable<ScanRecord>()
                .Where(x => x.stationgroup == record.stationgroup
                    && x.palletno == ledger.palletno
                    && x.taskid == owner.id
                    && x.recognitionstatus == "NG"
                    && (x.tracecode == "0" || x.tracecode == "")
                    && x.processstatus != "发送成功" && x.processstatus != "补发成功"
                    && x.processstatus != "已补录" && x.processstatus != "处理中"
                    && x.processstatus != "待WMS确认" && x.processstatus != "待重发")
                .OrderBy(x => x.id).FirstAsync();
            if (gap == null)
                return (null, true, "托盘 " + ledger.palletno + " 已扫满计划但WMS未确认完成（确认"
                    + (ledger.wmsconfirmedquantity ?? 0) + "/" + ledger.planquantity + "，剩余"
                    + (ledger.wmsremainingquantity?.ToString() ?? "未知") + "），本箱未计数，请人工核对");

            gap.recognitionstatus = record.recognitionstatus;
            gap.productiondate = record.productiondate;
            gap.expirydate = record.expirydate;
            gap.productbatchno = record.productbatchno;
            gap.tracecode = record.tracecode;
            gap.internalcode = record.internalcode;
            gap.processstatus = "处理中";
            gap.processmessage = "视觉补扫命中托盘 " + ledger.palletno + " 的原不合格记录，按补录处理";
            await db.Updateable(gap).UpdateColumns(x => new
            {
                x.recognitionstatus,
                x.productiondate,
                x.expirydate,
                x.productbatchno,
                x.tracecode,
                x.internalcode,
                x.processstatus,
                x.processmessage
            }).Where(x => x.id == gap.id).ExecuteCommandAsync();
            return (gap, false, "");
        }

        /// <summary>WMS 数量按整数箱数返回，超出 int 范围视为无效。</summary>
        private static int? ToNullableInt(decimal? value)
            => value is { } v && v >= int.MinValue && v <= int.MaxValue ? decimal.ToInt32(decimal.Truncate(v)) : null;

        /// <summary>这一托是否还需要扫码：按计划箱数判断，避免拆垛中扫码追平实时已拆数后被当成已扫满。</summary>
        private static bool NeedsScan(TaskInfo task)
        {
            int target = task.destackboxcount > 0 ? task.destackboxcount : task.boxcount;
            return target <= 0 || task.visionscancount < target;
        }

        /// <summary>
        /// 按台账记录找到可继续扫码的任务：托盘与台账一致，任务已结单（status=8）或异常结案（status=9）
        /// 仍允许绑定迟到在途箱，只是不再写 PLC；用于拆垛任务暂停、停在检验不合格待处理或结单后补报漏扫箱。
        /// </summary>
        private static async Task<TaskInfo?> FindLedgerTaskAsync(ISqlSugarClient db,
            DestackQuantityRecord ledger, string? palletNo)
        {
            if (ledger.taskid <= 0 || string.IsNullOrWhiteSpace(palletNo)) return null;
            TaskInfo? task = await db.Queryable<TaskInfo>().InSingleAsync(ledger.taskid);
            if (task == null) return null;
            return string.Equals(task.palletno, palletNo, StringComparison.Ordinal) ? task : null;
        }

        /// <summary>同一任务链内已上报过的同一箱视为视觉重试：国内模式按监管码判重，国外模式按内部箱码判重。</summary>
        private static async Task<ScanRecord?> FindTaskDuplicateAsync(ISqlSugarClient db, TaskInfo owner, ScanRecord record)
        {
            string key = ScanKey(owner, record);
            if (key.Length == 0) return null;

            long taskId = owner.id;
            // 入盘任务结单时会把已收记录迁移给检验任务；-1 表示无父任务，不会匹配任何记录。
            long parentId = owner.parenttaskid > 0 ? owner.parenttaskid : -1;
            List<ScanRecord> candidates;
            if (owner.wmsscanrequired)
            {
                // 国内模式监管码每箱唯一，内部箱码可能是物料代码，同托盘多箱相同，不能用于判重。
                candidates = await db.Queryable<ScanRecord>()
                    .Where(x => x.stationgroup == record.stationgroup
                        && (x.taskid == taskId || x.taskid == parentId)
                        && x.tracecode == record.tracecode)
                    .ToListAsync();
            }
            else
            {
                // 国外模式不逐箱上报监管码，视觉只提供内部箱码；同托盘重试同一箱时内部箱码一致。
                candidates = await db.Queryable<ScanRecord>()
                    .Where(x => x.stationgroup == record.stationgroup
                        && (x.taskid == taskId || x.taskid == parentId)
                        && x.internalcode == record.internalcode)
                    .ToListAsync();
            }
            foreach (ScanRecord candidate in candidates)
            {
                if (ScanKey(owner, candidate) == key) return candidate;
            }
            return null;
        }

        /// <summary>箱标识：国内模式以监管码为主，国外模式使用内部箱码。</summary>
        private static string ScanKey(TaskInfo owner, ScanRecord record)
        {
            if (owner.wmsscanrequired)
                return record.tracecode is not ("" or "0") ? "监管码:" + record.tracecode : "";
            return record.internalcode is not ("" or "0") ? "箱码:" + record.internalcode : "";
        }

        private static ScanReportResult CreateDuplicateResult(ScanRecord existing)
        {
            return new ScanReportResult
            {
                Success = true,
                Code = CodeSuccess,
                Message = "重复上报，已忽略（第 " + existing.retrycount + " 次重试）",
                Count = 0,
                Duplicate = true,
                ReceivedAt = existing.receivedat,
                RecordId = existing.id
            };
        }

        /// <summary>同一个箱码/监管码只保留一条扫码记录；监管码为 0 或缺失时无法判重，直接放行。</summary>
        private static async Task<ScanRecord?> FindRepeatedScanAsync(ISqlSugarClient db, ScanRecord record)
        {
            if (string.IsNullOrWhiteSpace(record.tracecode) || record.tracecode == "0"
                || record.tracecode.Length > 128)
                return null;
            return await db.Queryable<ScanRecord>()
                .Where(x => x.tracecode == record.tracecode)
                .OrderBy(x => x.id).FirstAsync();
        }

        /// <summary>
        /// 累加本箱计数：任务已扫数 +1，并累加托盘扫码数量台账。
        /// 必须与扫码记录插入在同一事务内提交，否则拆垛轮询按记录重算已扫数时会先看到记录、
        /// 后看到累加，把台账多算一箱，后面的真实箱子会被“已扫满计划”挡住无法入账。
        /// </summary>
        private static async Task CountScanAsync(ISqlSugarClient db, TaskInfo owner, CancellationToken token)
        {
            await db.Updateable<TaskInfo>().SetColumns(x => x.visionscancount == x.visionscancount + 1)
                .Where(x => x.id == owner.id).ExecuteCommandAsync();
            owner.visionscancount += 1;
            await DestackQuantityStore.IncrementScannedAsync(db, owner.palletno, owner.stationno, owner.id, token);
        }

        /// <summary>
        /// 一期扫码逐箱处理：
        /// WMS 托盘查询的“关联”决定国内/国外模式；每次上报都让任务出库箱计数加一。
        /// 国内模式逐箱按监管码上报 WMS；国外模式只累计数量，等拆垛完成按数量汇总上报。
        /// 两种模式每箱都要把合格/不合格结果回写 PLC 扫码区。
        /// </summary>
        private async Task<ScanReportResult> ProcessMatchedScanAsync(ISqlSugarClient db, ScanRecord record,
            TaskInfo owner, bool missingScan, bool allowPlc, CancellationToken token, bool countScan = true)
        {
            // 补录覆盖原 NG 记录时这一箱已经计过数，只上报 WMS/回写 PLC，不能重复累加计划数量。
            if (countScan)
                await CountScanAsync(db, owner, token);
            bool domestic = owner.wmsscanrequired;
            // 更早的扫码还没有 WMS/PLC 结论时，本箱结果先暂缓，保证 PLC 结果按扫码顺序下发。
            bool plcHold = await GroupHasEarlierUnresolvedScanAsync(db, record.stationgroup ?? 0, record.id);
            bool recognized = record.recognitionstatus == "OK";
            // 国内模式要求监管码有效才算合格；国外模式不再按监管码或箱码改判。
            bool codeUsable = !string.IsNullOrWhiteSpace(record.tracecode)
                && record.tracecode != "0" && record.tracecode.Length <= 128;
            bool boxCodeMissing = string.IsNullOrWhiteSpace(record.internalcode) || record.internalcode == "0";

            // 国外模式：视觉 OK/NG 一律给 PLC 写1（合格），避免箱子被分流；
            // 视觉结论只留在 WCS 记录里，OK+NG 都计入扫码数量，拆垛完成后按数量汇总上报。
            if (!domestic)
            {
                record.processstatus = "待汇总";
                record.plcresult = 1;
                record.plcpending = !allowPlc ? -1 : plcHold ? 1 : 0;
                record.processmessage = "国外模式，本箱已计数（视觉" + (recognized ? "OK" : "NG，仅WCS留痕") + "）"
                    + (boxCodeMissing ? "，内部箱码缺失待人工追溯" : "")
                    + (missingScan ? "（漏扫补录）" : "")
                    + (!allowPlc
                        ? "，补录记录不写PLC"
                        : plcHold
                            ? "，本站群前一托盘上报未完成，PLC合格结果暂缓下发"
                            : "，PLC已收到合格结果")
                    + "，拆垛完成后按数量上报WMS";
                await SaveProcessStatusAsync(record);
                if (plcHold || !allowPlc) return CreateResult(record, true, CodeSuccess, record.processmessage);

                ScanReportResult plc = await WritePlcResultAsync(record, 1, token);
                return plc.Success ? CreateResult(record, true, CodeSuccess, record.processmessage) : plc;
            }

            // 国内：视觉 NG 或监管码缺失判不合格，写2。
            if (!recognized || !codeUsable)
            {
                record.processstatus = "不合格";
                record.plcresult = 2;
                record.plcpending = !allowPlc ? -1 : plcHold ? 1 : 0;
                record.processmessage = (!recognized ? "视觉识别不合格" : "监管码缺失")
                    + (missingScan ? "（漏扫补录）" : "")
                    + (!allowPlc
                        ? "，补录记录不写PLC"
                        : plcHold
                            ? "，本站群前一托盘上报未完成，PLC不合格结果暂缓下发"
                            : "，PLC已收到不合格结果");
                await SaveProcessStatusAsync(record);
                if (plcHold || !allowPlc) return CreateResult(record, true, CodeSuccess, record.processmessage);

                ScanReportResult plc = await WritePlcResultAsync(record, 2, token);
                return plc.Success ? CreateResult(record, true, CodeSuccess, record.processmessage) : plc;
            }

            // 国内模式：WMS 先行，最多等 9 秒；WMS 接受才给 PLC 合格，明确拒绝给不合格，超时不写 PLC。
            record.processstatus = "待WMS确认";
            record.plcresult = 0;
            record.plcpending = 0;
            record.processmessage = missingScan
                ? "漏扫补录已保存，等待WMS确认监管码"
                : "已保存，等待WMS确认监管码";
            await SaveProcessStatusAsync(record);
            return await ReportWmsAndWritePlcAsync(db, record, owner, plcHold, missingScan, allowPlc, token);
        }

        /// <summary>同站群是否还有更早的扫码未得到 WMS/PLC 明确结论；有则后续箱的 PLC 结果必须排队。</summary>
        private static async Task<bool> GroupHasEarlierUnresolvedScanAsync(ISqlSugarClient db, int stationGroup,
            long recordId)
        {
            if (stationGroup < 61 || stationGroup > 67) return false;
            return await db.Queryable<ScanRecord>().AnyAsync(x => x.stationgroup == stationGroup
                && x.id < recordId
                && (x.processstatus == "处理中" || x.processstatus == "待WMS确认"
                    || x.processstatus == "待重发" || x.processstatus == "补录待WMS"
                    || x.plcpending == 1));
        }

        /// <summary>国内模式同步等待 WMS，最多等待配置秒数；根据明确结论决定是否写 PLC。</summary>
        private async Task<ScanReportResult> ReportWmsAndWritePlcAsync(ISqlSugarClient db, ScanRecord record,
            TaskInfo owner, bool plcHold, bool missingScan, bool allowPlc, CancellationToken token)
        {
            if (owner.wmsoutboundtaskid <= 0)
            {
                return await HandleWmsRejectedAsync(record, plcHold, missingScan, allowPlc,
                    "WMS出库任务号缺失，无法上报监管码", token);
            }

            int timeoutSeconds = Math.Clamp(
                _configuration.GetValue("ScanReportSettings:WmsSyncTimeoutSeconds", 9), 1, 60);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                WmsOperationReceipt? receipt = await _wms.ReportOutboundAsync(
                    new WmsOutboundReportRequest(owner.taskno + ":scan:" + record.id, owner.wmsoutboundtaskid,
                        record.palletno ?? owner.palletno, RegulatoryCode: record.tracecode,
                        Workstation: owner.stationno.ToString(CultureInfo.InvariantCulture)), timeout.Token);
                if (receipt == null)
                {
                    return await HandleWmsPendingAsync(record, plcHold, missingScan, allowPlc,
                        "WMS未返回有效回执", token);
                }
                return await HandleWmsAcceptedAsync(db, record, owner, receipt, plcHold, missingScan, allowPlc, token);
            }
            catch (WmsReportRejectedException ex)
            {
                return await HandleWmsRejectedAsync(record, plcHold, missingScan, allowPlc,
                    "WMS拒绝监管码：" + ex.Message, token);
            }
            catch (ArgumentException ex)
            {
                return await HandleWmsRejectedAsync(record, plcHold, missingScan, allowPlc,
                    "监管码上报参数无效：" + ex.Message, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return await HandleWmsPendingAsync(record, plcHold, missingScan, allowPlc,
                    "WMS未在" + timeoutSeconds + "秒内返回", token);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
            {
                return await HandleWmsPendingAsync(record, plcHold, missingScan, allowPlc, ex.Message, token);
            }
        }

        private async Task<ScanReportResult> HandleWmsAcceptedAsync(ISqlSugarClient db, ScanRecord record,
            TaskInfo owner, WmsOperationReceipt receipt, bool plcHold, bool missingScan, bool allowPlc,
            CancellationToken token)
        {
            record.processstatus = "发送成功";
            record.plcresult = 1;
            record.wmsconfirmedquantity = ToNullableInt(receipt.ConfirmedQuantity);
            record.wmsremainingquantity = ToNullableInt(receipt.RemainingQuantity);
            record.plcpending = !allowPlc ? -1 : plcHold ? 1 : 0;
            record.processmessage = (missingScan ? "漏扫补录：" : "") + "WMS已接受监管码"
                + (!allowPlc
                    ? "，补录记录不写PLC"
                    : plcHold
                        ? "，前序未完成，PLC合格结果暂缓"
                        : "，PLC已收到合格结果");
            await SaveProcessStatusAsync(record);
            if (record.wmsconfirmedquantity.HasValue && record.wmsremainingquantity.HasValue)
            {
                await DestackQuantityStore.UpdateWmsReceiptAsync(db, record.palletno ?? owner.palletno,
                    record.wmsconfirmedquantity.Value, record.wmsremainingquantity.Value, token,
                    record.taskid ?? owner.id);
                // 最后一箱确认且剩余为 0 时自动复检，满足条件直接结单，不再等人工核对。
                if (record.wmsremainingquantity == 0)
                    await DestackerFlowBusiness.TryAutoCloseInspectionAsync(db, record.palletno ?? owner.palletno,
                        _logService, token);
            }
            if (plcHold || !allowPlc) return CreateResult(record, true, CodeSuccess, record.processmessage);

            ScanReportResult write = await WritePlcResultAsync(record, 1, token);
            return write.Success ? CreateResult(record, true, CodeSuccess, record.processmessage) : write;
        }

        /// <summary>
        /// WMS 明确拒绝：PLC 写不合格分流不阻塞，记录保持 WMS拒绝 留人工处理。
        /// 不能自动改绑下一托：上一托未结单前，本箱仍属于当前托盘，擅自切换会把箱子串到下一托。
        /// </summary>
        private async Task<ScanReportResult> HandleWmsRejectedAsync(ScanRecord record, bool plcHold,
            bool missingScan, bool allowPlc, string reason, CancellationToken token)
        {
            record.processstatus = "WMS拒绝";
            record.plcresult = 2;
            record.plcpending = !allowPlc ? -1 : plcHold ? 1 : 0;
            record.processmessage = (missingScan ? "漏扫补录：" : "") + reason
                + "，PLC已下发不合格分流，请核对后人工补发"
                + (!allowPlc
                    ? "，补录记录不写PLC"
                    : plcHold
                        ? "，前序未完成，PLC不合格结果暂缓"
                        : "");
            await SaveProcessStatusAsync(record);

            if (plcHold || !allowPlc)
                return CreateResult(record, false, 422, record.processmessage);
            ScanReportResult write = await WritePlcResultAsync(record, 2, token);
            return write.Success ? CreateResult(record, false, 422, record.processmessage) : write;
        }

        /// <summary>WMS 未给出明确结论：异常只记录，PLC 写不合格分流，后台继续重发不影响系统运行。</summary>
        private async Task<ScanReportResult> HandleWmsPendingAsync(ScanRecord record, bool plcHold,
            bool missingScan, bool allowPlc, string reason, CancellationToken token)
        {
            record.processstatus = "待重发";
            record.plcresult = 2;
            record.plcpending = !allowPlc ? -1 : plcHold ? 1 : 0;
            record.processmessage = (missingScan ? "漏扫补录：" : "") + reason
                + "，已转后台重发，PLC已下发不合格分流"
                + (!allowPlc
                    ? "，补录记录不写PLC"
                    : plcHold
                        ? "，前序未完成，PLC不合格结果暂缓"
                        : "");
            await SaveProcessStatusAsync(record);
            if (plcHold || !allowPlc) return CreateResult(record, false, 422, record.processmessage);

            ScanReportResult write = await WritePlcResultAsync(record, 2, token);
            return write.Success ? CreateResult(record, false, 422, record.processmessage) : write;
        }

        /// <summary>
        /// 前托上报完成后，按接收顺序补写暂缓下发的 PLC 扫码结果。
        /// 写失败时恢复原上报状态并保留暂缓标记，等待下一轮继续补写。
        /// </summary>
        public async Task FlushPendingPlcAsync(int stationGroup, CancellationToken token)
        {
            if (stationGroup < 61 || stationGroup > 67) return;
            List<ScanRecord> pending = await _db.Queryable<ScanRecord>()
                .Where(x => x.stationgroup == stationGroup && x.plcpending == 1)
                .OrderBy(x => x.id).Take(50).ToListAsync();
            if (pending.Count == 0) return;

            SemaphoreSlim stationLock = _stationLocks[stationGroup - 61];
            await stationLock.WaitAsync(token);
            try
            {
                foreach (ScanRecord record in pending)
                {
                    token.ThrowIfCancellationRequested();
                    // WMS 还没有明确结论时不能写 PLC；它是最早的未决箱，后面的也必须继续等。
                    if (record.processstatus is "处理中" or "待WMS确认" or "待重发" or "补录待WMS")
                        return;
                    if (await GroupHasEarlierUnresolvedScanAsync(_db, stationGroup, record.id))
                        return;

                    short result;
                    if (record.plcresult is 1 or 2)
                        result = (short)record.plcresult;
                    else
                    {
                        // plcresult 尚未被 WMS 成功/拒绝路径赋值：不能绕过 WMS 检查写 1 放行，
                        // 一律按 2 不合格分流，不阻塞系统，留待后台重试。
                        result = 2;
                        record.processmessage = (record.processmessage ?? "")
                            + "；PLC结果兜底为不合格（plcresult未被WMS流程明确赋值）";
                    }
                    string originalStatus = record.processstatus;
                    string originalMessage = record.processmessage ?? "";
                    ScanReportResult write = await WritePlcResultAsync(record, result, token);
                    if (!write.Success)
                    {
                        record.plcpending = 1;
                        record.processstatus = originalStatus;
                        record.processmessage = write.Message;
                        await _db.Updateable(record)
                            .UpdateColumns(x => new { x.processstatus, x.processmessage, x.plcpending, x.plcresult })
                            .Where(x => x.id == record.id).ExecuteCommandAsync();
                        return;
                    }

                    record.plcpending = 0;
                    if (originalStatus == "PLC回写失败")
                    {
                        // 失败时只落了失败状态，没有进入后续上报流程；补写成功后恢复应处状态。
                        TaskInfo? owner = record.taskid is { } ownerTaskId
                            ? await _db.Queryable<TaskInfo>().InSingleAsync(ownerTaskId) : null;
                        if (result == 2)
                        {
                            record.processstatus = owner != null && owner.wmsscanrequired ? "WMS拒绝" : "不合格";
                            record.processmessage = "已补写PLC结果不合格";
                        }
                        else if (owner != null && owner.wmsscanrequired)
                        {
                            record.processstatus = "发送成功";
                            record.processmessage = "已补写PLC结果合格，WMS监管码已接受";
                        }
                        else
                        {
                            record.processstatus = "待汇总";
                            record.processmessage = "已补写PLC结果合格，拆垛完成后按数量上报WMS";
                        }
                    }
                    else
                    {
                        record.processstatus = originalStatus;
                        record.processmessage = originalMessage + "；已补写PLC结果" + (result == 1 ? "合格" : "不合格");
                    }
                    await _db.Updateable(record)
                        .UpdateColumns(x => new { x.processstatus, x.processmessage, x.plcpending, x.plcresult })
                        .Where(x => x.id == record.id).ExecuteCommandAsync();
                }
            }
            finally
            {
                stationLock.Release();
            }
        }

        /// <summary>
        /// WMS 有明确结论后立即尝试写 PLC；若同站群还有更早未决扫码/前托未完成，则置为暂缓等后台补写。
        /// </summary>
        public async Task ResolvePlcAsync(long recordId, CancellationToken token)
        {
            ScanRecord? record = await _db.Queryable<ScanRecord>().InSingleAsync(recordId);
            if (record?.stationgroup is not (>= 61 and <= 67)) return;
            if (record.plcpending == -1 || record.plcresult is not (1 or 2)) return;

            int stationGroup = record.stationgroup.Value;
            SemaphoreSlim stationLock = _stationLocks[stationGroup - 61];
            await stationLock.WaitAsync(token);
            try
            {
                record = await _db.Queryable<ScanRecord>().InSingleAsync(recordId);
                if (record == null || record.plcpending == -1 || record.plcresult is not (1 or 2)) return;
                if (await GroupHasEarlierUnresolvedScanAsync(_db, stationGroup, record.id))
                {
                    record.plcpending = 1;
                    await _db.Updateable(record).UpdateColumns(x => new { x.plcpending })
                        .Where(x => x.id == record.id).ExecuteCommandAsync();
                    return;
                }

                ScanReportResult write = await WritePlcResultAsync(record, (short)record.plcresult, token);
                record.plcpending = write.Success ? 0 : 1;
                await _db.Updateable(record).UpdateColumns(x => new { x.plcpending })
                    .Where(x => x.id == record.id).ExecuteCommandAsync();
            }
            finally
            {
                stationLock.Release();
            }
        }

        /// <summary>
        /// 人工删除未成功上传的扫码记录：成功记录不允许删除；失败记录删除后回退本地已扫数量，
        /// 不修改 WMS 确认/剩余数量，避免影响已经上传成功的箱数。
        /// </summary>
        public async Task<ScanReportResult> DeleteFailedAsync(long recordId,
            CancellationToken cancellationToken = default)
        {
            using ISqlSugarClient db = _db.CopyNew();
            ScanRecord? record = await db.Queryable<ScanRecord>().InSingleAsync(recordId);
            if (record == null) return Fail(404, "扫码记录不存在");
            if (record.processstatus is "发送成功" or "补发成功" or "已补录")
                return Fail(409, "已成功上传的记录不能删除");
            if (record.processstatus is "处理中" or "待转发" or "待汇总" or "待重发")
                return Fail(409, "记录正在处理中，请稍后再删除");
            bool counted = record.taskid.HasValue
                && record.processstatus is not ("待人工核对" or "已忽略");
            long taskId = record.taskid ?? 0;
            await db.Ado.BeginTranAsync();
            try
            {
                await db.Deleteable<ScanRecord>().Where(x => x.id == recordId).ExecuteCommandAsync();
                if (counted && taskId > 0)
                {
                    await db.Updateable<TaskInfo>()
                        .SetColumns(x => x.visionscancount == x.visionscancount - 1)
                        .Where(x => x.id == taskId && x.visionscancount > 0)
                        .ExecuteCommandAsync();
                }
                if (counted)
                    await DestackQuantityStore.DecrementScannedAsync(db, record.palletno ?? "",
                        cancellationToken);
                await db.Ado.CommitTranAsync();
            }
            catch
            {
                await db.Ado.RollbackTranAsync();
                throw;
            }
            return new ScanReportResult
            {
                Success = true,
                Code = 200,
                Message = counted
                    ? "已删除失败扫码记录，本地已扫数量减 1，WMS 已确认数量不变"
                    : "已删除失败扫码记录，未影响计划和已上传数量",
                Count = counted ? -1 : 0,
                RecordId = recordId,
                ReceivedAt = record.receivedat
            };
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

        /// <summary>
        /// 漏扫补录：按托盘补一条实际监管码记录，直接绑定台账任务并走 WMS 先行流程。
        /// 任务已结束时拒绝，避免把结果写到下一托的 PLC 扫码区。
        /// </summary>
        public async Task<ScanReportResult> ReportMissingAsync(MissingScanRequest request, string sourceIp,
            CancellationToken cancellationToken = default)
        {
            string? validationError = ValidateRequest(request, false);
            if (validationError != null) return Fail(CodeBadRequest, validationError);
            string palletNo = request.PalletNo?.Trim() ?? "";
            if (palletNo.Length == 0 || palletNo == "0")
                return Fail(CodeBadRequest, "漏扫补录必须填写托盘号");

            using ISqlSugarClient db = _db.CopyNew();
            DestackQuantityRecord? ledger = await DestackQuantityStore.GetAsync(db, palletNo);
            if (ledger == null) return Fail(404, "未找到该托盘的拆垛数量台账");
            int target = ledger.plcdestackedquantity > 0 ? ledger.plcdestackedquantity : ledger.planquantity;
            if (ledger.scanlocked == 0 && (target <= 0 || ledger.scannedquantity >= target))
                return Fail(409, "该托盘当前没有漏扫缺口，无需补录");

            TaskInfo? task = ledger.taskid > 0
                ? await db.Queryable<TaskInfo>().InSingleAsync(ledger.taskid) : null;
            if (task == null) return Fail(409, "台账关联任务不存在，请走WMS人工补录");
            if (task.status is 8 or 9)
                return Fail(409, "原拆垛任务已结束，请走WMS人工补录，不再写PLC");

            ScanRecord record = CreateRecord(request, sourceIp);
            record.palletno = palletNo;
            record.taskid = task.id;
            record.processstatus = "处理中";
            record.processmessage = "漏扫补录，等待处理";
            // 只有任务仍停在拆垛数量核对、工位还在等这一托时，才允许补写 PLC 结果。
            bool allowPlc = task.status == 3 && task.flowstep == 92;

            SemaphoreSlim stationLock = _stationLocks[request.StationGroup - 61];
            await stationLock.WaitAsync(cancellationToken);
            try
            {
                ScanRecord? duplicate = await FindTaskDuplicateAsync(db, task, record);
                if (duplicate != null)
                {
                    int retry = duplicate.retrycount + 1;
                    await db.Updateable<ScanRecord>().SetColumns(x => x.retrycount == retry)
                        .Where(x => x.id == duplicate.id).ExecuteCommandAsync();
                    duplicate.retrycount = retry;
                    return CreateDuplicateResult(duplicate);
                }
                // 与视觉上报一致：补录记录插入和计数同一事务提交，避免轮询重算时把台账多算一箱。
                await db.Ado.BeginTranAsync();
                try
                {
                    record.id = await db.Insertable(record).ExecuteReturnBigIdentityAsync();
                    await CountScanAsync(db, task, cancellationToken);
                    await db.Ado.CommitTranAsync();
                }
                catch
                {
                    await db.Ado.RollbackTranAsync();
                    throw;
                }
            }
            finally
            {
                stationLock.Release();
            }

            return await ProcessMatchedScanAsync(db, record, task, true, allowPlc, cancellationToken, false);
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

            // 补发只能针对记录本身的托盘和 WMS 任务：前端传入值只用于补齐记录未绑定的旧数据。
            // 不校验会出现把 A 托的码报到 B 托任务上、回执又写回 A 托台账的串数问题。
            string recordPallet = record.palletno?.Trim() ?? "";
            string requestPallet = request.PalletNo?.Trim() ?? "";
            if (recordPallet.Length > 0 && requestPallet.Length > 0 && requestPallet != "0"
                && !string.Equals(requestPallet, recordPallet, StringComparison.Ordinal))
                return CreateResult(record, false, 409,
                    "补发托盘号 " + requestPallet + " 与扫码记录 " + recordPallet + " 不一致，已拒绝上报");

            long recordWmsTaskId = await ResolveRecordWmsTaskIdAsync(db, record);
            if (recordWmsTaskId > 0 && request.WmsTaskId.Value != recordWmsTaskId)
                return CreateResult(record, false, 409,
                    "补发 WMS 任务 " + request.WmsTaskId.Value + " 与扫码记录所属任务 " + recordWmsTaskId
                    + " 不一致，已拒绝上报");

            string palletNo = recordPallet.Length > 0 ? recordPallet : requestPallet;
            long wmsTaskId = recordWmsTaskId > 0 ? recordWmsTaskId : request.WmsTaskId.Value;
            string? code = (request.TraceCode ?? record.tracecode)?.Trim();
            if (palletNo is "" or "0" || string.IsNullOrEmpty(code) || code == "0")
                return CreateResult(record, false, CodeBadRequest, "请填写托盘号和有效的产品追溯码");

            // 手持补发与视觉记录统一判重：同一监管码已有其他记录时不再重复上报 WMS，避免生成两条同码记录。
            long? taskId = record.taskid;
            ScanRecord? duplicate = await db.Queryable<ScanRecord>()
                .Where(x => x.id != record.id && x.tracecode == code
                    && x.stationgroup == record.stationgroup
                    && (x.palletno == palletNo || (taskId != null && x.taskid == taskId)))
                .OrderBy(x => x.id).FirstAsync();
            if (duplicate != null)
            {
                // 重复码按不合格处理，并清掉本条记录的追溯码，留作扫码枪补扫占位。
                record.processstatus = "不合格";
                record.tracecode = "0";
                record.processmessage = "与记录 " + duplicate.id
                    + " 同一监管码重复，按不合格处理，追溯码已清空，等待扫码枪补扫";
                await db.Updateable(record)
                    .UpdateColumns(x => new { x.processstatus, x.processmessage, x.tracecode })
                    .Where(x => x.id == record.id).ExecuteCommandAsync();
                return CreateResult(record, false, 409, record.processmessage);
            }

            // 扫码补发只把这一条不合格记录改为补发成功，不累加重试次数，也不回写台账上报数量。
            // 原始扫码记录继续供 PLC1 汇总；手工回传以请求流水号在 WMS 去重。 
            var report = new WmsOutboundReportRequest(request.RequestId.Trim(), wmsTaskId, palletNo,
                RegulatoryCode: code, Workstation: request.Workstation?.Trim());
            try
            {
                WmsOperationReceipt? receipt = await _wms.ReportOutboundAsync(report, token);
                if (receipt == null)
                {
                    return CreateResult(record, false, CodePending,
                        "未收到 WMS 有效回执，请保留原请求流水号重试");
                }

                record.processstatus = "补发成功";
                record.processmessage = "人工补发WMS成功，流水号 " + report.RequestId;
                // 把本次补发的箱码/监管码写回记录，避免产品追溯码一直显示 0。
                record.tracecode = code;
                // 保存WMS回执的累计确认/剩余数量，零拆托盘离位前按该回执校验。
                int? confirmed = ToNullableInt(receipt.ConfirmedQuantity);
                int? remaining = ToNullableInt(receipt.RemainingQuantity);
                record.wmsconfirmedquantity = confirmed;
                record.wmsremainingquantity = remaining;
                await db.Updateable(record)
                    .UpdateColumns(x => new
                    {
                        x.processstatus, x.processmessage, x.tracecode,
                        x.wmsconfirmedquantity, x.wmsremainingquantity
                    })
                    .Where(x => x.id == record.id).ExecuteCommandAsync();
                // 同步台账已上报数量：计划页面按 已确认/计划 展示，确认达到计划且剩余为0时标记上报完成。
                if (confirmed.HasValue && remaining.HasValue && !string.IsNullOrWhiteSpace(record.palletno))
                {
                    await DestackQuantityStore.UpdateWmsReceiptAsync(db, record.palletno,
                        confirmed.Value, remaining.Value, token, record.taskid);
                    // 人工补发拿到全部确认回执后自动复检，避免数据已齐仍停在待人工核对。
                    if (remaining.Value == 0)
                        await DestackerFlowBusiness.TryAutoCloseInspectionAsync(db, record.palletno,
                            _logService, token);
                }
                return CreateResult(record, true, CodeSuccess,
                    "WMS 已确认扫码实绩，流水号 " + report.RequestId);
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
                await SavePendingResendAsync(db, record, code);
                return CreateResult(record, false, 502, exception.Message + "。请使用原请求流水号重试");
            }
            catch (InvalidOperationException exception)
            {
                await SavePendingResendAsync(db, record, code);
                return CreateResult(record, false, 502, exception.Message);
            }
        }

        /// <summary>
        /// 取扫码记录所属的 WMS 出库任务：优先记录绑定的任务，其次按托盘号取最近一条有 WMS 任务号的任务。
        /// 补发只允许报到这个任务上，避免前端传错任务后把别的托盘的码报出去。
        /// </summary>
        private static async Task<long> ResolveRecordWmsTaskIdAsync(ISqlSugarClient db, ScanRecord record)
        {
            if (record.taskid is > 0)
            {
                long byTask = await db.Queryable<TaskInfo>()
                    .Where(x => x.id == record.taskid!.Value)
                    .Select(x => x.wmsoutboundtaskid).FirstAsync();
                if (byTask > 0) return byTask;
            }
            string pallet = record.palletno?.Trim() ?? "";
            if (pallet.Length == 0) return 0;
            return await db.Queryable<TaskInfo>()
                .Where(x => x.palletno == pallet && x.wmsoutboundtaskid > 0)
                .OrderByDescending(x => x.id)
                .Select(x => x.wmsoutboundtaskid).FirstAsync();
        }

        /// <summary>
        /// 补发未拿到 WMS 回执时先保留扫入的监管码，避免失败后码丢失、再次补发时被其他码覆盖。
        /// </summary>
        private static async Task SavePendingResendAsync(ISqlSugarClient db, ScanRecord record, string code)
        {
            if (string.IsNullOrWhiteSpace(code) || code == "0") return;
            if (record.tracecode == code) return;
            record.tracecode = code;
            record.processmessage = "补发未完成，已保留监管码 " + code + "，请用原流水号重试";
            await db.Updateable(record)
                .UpdateColumns(x => new { x.tracecode, x.processmessage })
                .Where(x => x.id == record.id).ExecuteCommandAsync();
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
            await _plcWriteLock.WaitAsync(cancellationToken);
            try
            {
                return await WritePlcResultCoreAsync(record, result, cancellationToken);
            }
            finally
            {
                _plcWriteLock.Release();
            }
        }

        private async Task<ScanReportResult> WritePlcResultCoreAsync(ScanRecord record, short result,
            CancellationToken cancellationToken)
        {
            // 先记录本次应写结果；即使后面 PLC 写失败，后台也能按该值补写。
            record.plcresult = result;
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
                // PLC 还没处理完上一条时短期等待它清零，清零后立即响应本箱；
                // 超过等待时间仍为 1 才返回忙，避免视觉请求长时间挂起。
                for (int attempt = 0; attempt < 25 && S7Codec.ReadInt16(flag.Data, 0) != 0; attempt++)
                {
                    await Task.Delay(200, cancellationToken);
                    flag = await ReadFlagAsync(plcCode, offset, cancellationToken);
                    if (!flag.Success || flag.Data.Length != 2)
                    {
                        return await SaveProcessFailureAsync(record, 502,
                            plcCode + " 读取扫码收到标志失败：" + flag.ErrorMessage);
                    }
                }
                if (S7Codec.ReadInt16(flag.Data, 0) != 0)
                {
                    return await SaveProcessFailureAsync(record, 409,
                        "PLC正在处理上一条扫码结果，请等待收到标志清零");
                }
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

            record.plcresult = result;
            record.plcpending = 0;
            await _db.Updateable(record)
                .UpdateColumns(x => new { x.plcresult, x.plcpending })
                .Where(x => x.id == record.id).ExecuteCommandAsync();
            return CreateResult(record, true, CodeSuccess, "PLC已收到扫码结果");
        }

        private async Task SaveProcessStatusAsync(ScanRecord record)
        {
            await _db.Updateable(record)
                .UpdateColumns(x => new { x.processstatus, x.processmessage, x.plcpending, x.plcresult })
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
            // 把 PLC 失败状态写回扫码记录，并标记暂缓补写：后台轮询会持续重试 PLC 结果写入。
            record.processstatus = "PLC回写失败";
            record.processmessage = message;
            record.plcpending = 1;
            await _db.Updateable(record)
                .UpdateColumns(x => new { x.processstatus, x.processmessage, x.plcpending, x.plcresult })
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

            // 2026-12-15 起四台 PLC 扫码区偏移一致：第一组 258，第二组 264（每组 6 字节）。
            offset = group % 2 == 0 ? 264 : 258;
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
            record.scansource = SourceVision;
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

        // ===== 扫码枪补发 / 漏扫补箱 =====

        /// <summary>扫码枪配置：按当前活动托盘返回国内/国外模式、托盘和扫码进度。</summary>
        public async Task<ScanGunConfigResult> GetGunConfigAsync(int stationGroup,
            CancellationToken cancellationToken)
        {
            if (stationGroup < 61 || stationGroup > 67)
                return new ScanGunConfigResult
                {
                    Success = false, Code = CodeBadRequest, Message = "stationGroup 必须为 61～67",
                    StationGroup = stationGroup
                };

            using ISqlSugarClient db = _db.CopyNew();
            (DestackQuantityRecord? ledger, TaskInfo? task) = await FindGunTargetAsync(db, stationGroup);
            bool domestic;
            if (task != null)
            {
                domestic = task.wmsscanrequired;
            }
            else
            {
                // 没有活动托盘时用本站群最近一条拆垛检验任务的模式，保证扫码枪界面仍能显示应扫码类型。
                int start = stationGroup * 100;
                TaskInfo? last = await db.Queryable<TaskInfo>()
                    .Where(x => x.stationno >= start && x.stationno < start + 100
                        && x.businesstype == PlcTaskBusiness.DestackInspection)
                    .OrderByDescending(x => x.id).FirstAsync();
                domestic = last?.wmsscanrequired ?? true;
            }

            ScanGunConfigResult result = new ScanGunConfigResult
            {
                Success = true,
                Code = CodeSuccess,
                StationGroup = stationGroup,
                Domestic = domestic,
                Mode = domestic ? "国内" : "国外",
                CodeType = domestic ? "追溯码" : "箱码"
            };
            if (task == null)
            {
                result.HasActivePallet = false;
                result.Message = "本站群当前没有待扫托盘";
                return result;
            }

            int plan = ledger != null && ledger.planquantity > 0
                ? ledger.planquantity
                : task.destackboxcount > 0 ? task.destackboxcount : task.boxcount;
            result.HasActivePallet = true;
            result.Message = "ok";
            result.PalletNo = task.palletno;
            result.TaskId = task.id;
            result.WmsTaskId = task.wmsoutboundtaskid;
            result.PlanQuantity = plan;
            result.ScannedQuantity = ledger?.scannedquantity ?? task.visionscancount;
            result.PendingNgCount = domestic
                ? await db.Queryable<ScanRecord>()
                    .Where(x => x.stationgroup == stationGroup
                        && x.taskid == task.id
                        && x.processstatus != "发送成功" && x.processstatus != "补发成功"
                        && x.processstatus != "已补录"
                        && (x.recognitionstatus == "NG" || x.processstatus == "不合格"
                            || x.processstatus == "WMS拒绝" || x.processstatus == "待重发"
                            || x.processstatus == "占位待补扫"))
                    .CountAsync()
                : await db.Queryable<ScanRecord>()
                    .Where(x => x.stationgroup == stationGroup
                        && x.taskid == task.id
                        && x.processstatus != "补发成功" && x.processstatus != "已补录"
                        && (x.recognitionstatus == "NG" || x.internalcode == "" || x.internalcode == "0"))
                    .CountAsync();
            return result;
        }

        /// <summary>扫码枪补发视觉 NG 或漏扫补箱，由 WCS 判定成功/失败并写入 PLC 结果。</summary>
        public async Task<ScanGunReportResult> GunReportAsync(ScanGunReportRequest request, string sourceIp,
            CancellationToken cancellationToken = default)
        {
            string code = (request.Code ?? "").Trim();
            if (request.StationGroup < 61 || request.StationGroup > 67)
                return GunFail(CodeBadRequest, "stationGroup 必须为 61～67");
            if (string.IsNullOrEmpty(code) || code == "0")
                return GunFail(CodeBadRequest, "扫码内容不能为空");
            if (code.Length > 64)
                return GunFail(CodeBadRequest, "扫码内容长度不能超过 64 个字符");

            using ISqlSugarClient db = _db.CopyNew();
            (DestackQuantityRecord? ledger, TaskInfo? task) = await FindGunTargetAsync(db, request.StationGroup);
            if (task == null)
                return GunFail(409, "本站群当前没有待补扫的托盘");

            bool domestic = task.wmsscanrequired;
            // 61/62 且任务仍在扫码核对/检验异常阶段才允许写 PLC；已结束或结果发布阶段只补 WMS。
            bool plcWritable = task.status is not (8 or 9) && task.groupno == 1
                && task.flowstep is 91 or 92 or 95;
            string noPlcReason = task.status is 8 or 9
                ? "任务已结束，仅补WMS，PLC未写"
                : task.groupno == 1
                    ? "任务已进入检验发布阶段，PLC未写"
                    : "63~67站群未闭环，PLC未写";
            string codeType = domestic ? "监管码" : "箱码";

            ScanRecord? duplicate = await FindGunDuplicateAsync(db, task, request.StationGroup, code, domestic);
            if (duplicate != null)
                return GunFail(409, "该" + codeType + "已在托盘 " + task.palletno + " 上报成功，请勿重复扫描",
                    task, domestic);

            ScanRecord? pending = await FindGunPendingNgAsync(db, task, request.StationGroup, domestic);
            if (pending != null)
                return await ProcessGunSupplementAsync(db, pending, task, code, domestic, plcWritable, noPlcReason,
                    request.StationGroup, cancellationToken);

            return await ProcessGunUploadAsync(db, ledger, task, code, domestic, plcWritable, noPlcReason, sourceIp,
                request.StationGroup, cancellationToken);
        }

        /// <summary>
        /// 查找本站群当前可补扫的托盘：优先活动任务，其次 WMS 未完成的已结束国内任务，最后按活动任务兜底。
        /// </summary>
        private static async Task<(DestackQuantityRecord? Ledger, TaskInfo? Task)> FindGunTargetAsync(
            ISqlSugarClient db, int stationGroup)
        {
            int start = stationGroup * 100;
            List<DestackQuantityRecord> ledgers = await db.Queryable<DestackQuantityRecord>()
                .Where(x => x.stationno >= start && x.stationno < start + 100 && x.wmsreportsuccess == 0)
                .OrderBy(x => x.id).ToListAsync();
            foreach (DestackQuantityRecord ledger in ledgers)
            {
                if (ledger.taskid <= 0) continue;
                TaskInfo? task = await db.Queryable<TaskInfo>().InSingleAsync(ledger.taskid);
                if (task == null || task.status is 8 or 9) continue;
                if (!string.Equals(task.palletno, ledger.palletno, StringComparison.Ordinal)) continue;
                // 拆垛已完成、检验结果发布等尾段仍允许补扫；未开始拆垛（flowstep<91）不接收。
                if (task.flowstep is not (91 or 92 or 93 or 94 or 95 or 96 or 97)) continue;
                return (ledger, task);
            }

            // 没有活动托盘时，允许把 WMS 未上报完成的已结束国内任务作为补扫目标：
            // 只补 WMS、不写 PLC，避免旧托盘缺口长期无人处理。按台账倒序取最近一托。
            for (int index = ledgers.Count - 1; index >= 0; index--)
            {
                DestackQuantityRecord ledger = ledgers[index];
                if (ledger.taskid <= 0) continue;
                TaskInfo? task = await db.Queryable<TaskInfo>().InSingleAsync(ledger.taskid);
                if (task == null || task.status is not (8 or 9)) continue;
                if (!task.wmsscanrequired) continue;
                if (task.wmsoutboundtaskid <= 0) continue;
                if (!string.Equals(task.palletno, ledger.palletno, StringComparison.Ordinal)) continue;
                return (ledger, task);
            }

            // 台账没有时按活动任务兜底，主要覆盖 63~67 尚未生成台账的任务。
            int groupNo = (int)TaskGroupHelper.GetGroupByStation(stationGroup * 100);
            List<TaskInfo> owners = await DestackerFlowBusiness.ScanOwners(db, groupNo, stationGroup)
                .Take(4).ToListAsync();
            TaskInfo? owner = owners.Where(x => x.flowstep is 91 or 92 or 95)
                .OrderBy(x => x.id).FirstOrDefault();
            if (owner == null) return (null, null);
            DestackQuantityRecord? ownerLedger = await DestackQuantityStore.GetAsync(db, owner.palletno);
            return (ownerLedger, owner);
        }

        /// <summary>同一任务链内该码是否已上报成功，避免重复扫入同一条码。</summary>
        private static async Task<ScanRecord?> FindGunDuplicateAsync(ISqlSugarClient db, TaskInfo task,
            int stationGroup, string code, bool domestic)
        {
            long parentId = task.parenttaskid > 0 ? task.parenttaskid : -1;
            if (domestic)
            {
                return await db.Queryable<ScanRecord>()
                    .Where(x => x.stationgroup == stationGroup
                        && (x.taskid == task.id || x.taskid == parentId)
                        && x.tracecode == code
                        && (x.processstatus == "发送成功" || x.processstatus == "补发成功"
                            || x.processstatus == "已补录"))
                    .OrderBy(x => x.id).FirstAsync();
            }

            return await db.Queryable<ScanRecord>()
                .Where(x => x.stationgroup == stationGroup
                    && (x.taskid == task.id || x.taskid == parentId)
                    && x.internalcode == code
                    && (x.processstatus == "发送成功" || x.processstatus == "补发成功"
                        || x.processstatus == "已补录" || x.processstatus == "待汇总"))
                .OrderBy(x => x.id).FirstAsync();
        }

        /// <summary>查找当前托盘最早一条待补发的 NG 记录。</summary>
        private static async Task<ScanRecord?> FindGunPendingNgAsync(ISqlSugarClient db, TaskInfo task,
            int stationGroup, bool domestic)
        {
            long parentId = task.parenttaskid > 0 ? task.parenttaskid : -1;
            if (domestic)
            {
                return await db.Queryable<ScanRecord>()
                    .Where(x => x.stationgroup == stationGroup
                        && (x.taskid == task.id || x.taskid == parentId)
                        && x.processstatus != "发送成功" && x.processstatus != "补发成功"
                        && x.processstatus != "已补录"
                        && (x.recognitionstatus == "NG" || x.processstatus == "不合格"
                            || x.processstatus == "WMS拒绝" || x.processstatus == "待重发"
                            || x.processstatus == "占位待补扫"))
                    .OrderBy(x => x.id).FirstAsync();
            }

            return await db.Queryable<ScanRecord>()
                .Where(x => x.stationgroup == stationGroup
                    && (x.taskid == task.id || x.taskid == parentId)
                    && x.processstatus != "补发成功" && x.processstatus != "已补录"
                    && (x.recognitionstatus == "NG" || x.internalcode == "" || x.internalcode == "0"))
                .OrderBy(x => x.id).FirstAsync();
        }

        /// <summary>补发视觉 NG 记录：写入扫到的码，按 WMS 结论写 PLC 合格/不合格。</summary>
        private async Task<ScanGunReportResult> ProcessGunSupplementAsync(ISqlSugarClient db, ScanRecord pending,
            TaskInfo task, string code, bool domestic, bool plcWritable, string noPlcReason, int stationGroup,
            CancellationToken token)
        {
            SemaphoreSlim stationLock = _stationLocks[stationGroup - 61];
            await stationLock.WaitAsync(token);
            try
            {
                ScanRecord? record = await db.Queryable<ScanRecord>().InSingleAsync(pending.id);
                if (record == null || record.taskid != task.id || record.stationgroup != stationGroup)
                    return GunFail(409, "补发目标已变化，请重新扫码", task, domestic, action: "补发");
                // 锁内复核：视觉/其他补发可能已把这条记录处理完成，不能再次覆盖。
                if (record.processstatus is "发送成功" or "补发成功" or "已补录")
                    return GunFail(409, "该记录已处理完成，请重新扫码", task, domestic, record, "补发");

                record.recognitionstatus = "OK";
                if (domestic)
                {
                    record.tracecode = code;
                    if (string.IsNullOrWhiteSpace(record.internalcode)) record.internalcode = "0";
                }
                else
                {
                    record.internalcode = code;
                    if (string.IsNullOrWhiteSpace(record.tracecode)) record.tracecode = "0";
                }
                record.scansource = SourceGunResend;
                record.processstatus = "处理中";
                record.processmessage = domestic ? "扫码枪补发，等待WMS确认监管码" : "扫码枪补发，等待处理";
                await db.Updateable(record)
                    .UpdateColumns(x => new
                    {
                        x.recognitionstatus, x.tracecode, x.internalcode,
                        x.scansource, x.processstatus, x.processmessage
                    })
                    .Where(x => x.id == record.id).ExecuteCommandAsync();

                bool plcHold = await GroupHasEarlierUnresolvedScanAsync(db, stationGroup, record.id);

                if (!domestic)
                {
                    // 国外模式不逐箱上报 WMS，本箱已计数；补发只补齐箱码并按合格写 PLC。
                    record.processstatus = "补发成功";
                    record.plcresult = 1;
                    record.plcpending = plcWritable ? (plcHold ? 1 : 0) : -1;
                    record.processmessage = "扫码枪补发成功，" + (plcWritable
                            ? (plcHold ? "前序未完成，PLC合格结果暂缓" : "PLC已收到合格结果")
                            : noPlcReason)
                        + "，拆垛完成后按数量上报WMS";
                    await SaveProcessStatusAsync(record);
                    if (plcWritable && !plcHold)
                    {
                        ScanReportResult write = await WritePlcResultAsync(record, 1, token);
                        if (!write.Success)
                            return GunFail(write.Code, write.Message, task, domestic, record);
                    }
                    return GunSuccess(record, task, "补发", 1, domestic);
                }

                if (task.wmsoutboundtaskid <= 0)
                {
                    record.processstatus = "不合格";
                    record.plcresult = 2;
                    record.plcpending = plcWritable ? (plcHold ? 1 : 0) : -1;
                    record.processmessage = "WMS出库任务号缺失，无法上报监管码" + (plcWritable
                        ? (plcHold ? "，前序未完成，PLC不合格结果暂缓" : "，PLC已下发不合格分流")
                        : "，" + noPlcReason);
                    await SaveProcessStatusAsync(record);
                    if (plcWritable && !plcHold)
                        await WritePlcResultAsync(record, 2, token);
                    return GunFail(422, record.processmessage, task, domestic, record);
                }

                // 国内模式：WMS 先行，最多等待配置秒数；流水号与后台自动重发保持同一口径。
                int timeoutSeconds = Math.Clamp(
                    _configuration.GetValue("ScanReportSettings:WmsSyncTimeoutSeconds", 9), 1, 60);
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                try
                {
                    WmsOperationReceipt? receipt = await _wms.ReportOutboundAsync(
                        new WmsOutboundReportRequest(task.taskno + ":gun:" + record.id, task.wmsoutboundtaskid,
                            record.palletno ?? task.palletno, RegulatoryCode: code,
                            Workstation: task.stationno.ToString(CultureInfo.InvariantCulture)), timeout.Token);
                    if (receipt == null)
                        return await HandleGunWmsPendingAsync(record, task, domestic, plcWritable, noPlcReason,
                            plcHold, "WMS未返回有效回执", token);
                    return await HandleGunWmsAcceptedAsync(db, record, task, receipt, domestic, plcWritable,
                        noPlcReason, plcHold, token);
                }
                catch (WmsReportRejectedException ex)
                {
                    return await HandleGunWmsRejectedAsync(record, task, domestic, plcWritable, noPlcReason,
                        plcHold, "WMS拒绝监管码：" + ex.Message, token);
                }
                catch (ArgumentException ex)
                {
                    return await HandleGunWmsRejectedAsync(record, task, domestic, plcWritable, noPlcReason,
                        plcHold, "监管码上报参数无效：" + ex.Message, token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return await HandleGunWmsPendingAsync(record, task, domestic, plcWritable, noPlcReason,
                        plcHold, "WMS未在" + timeoutSeconds + "秒内返回", token);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
                {
                    return await HandleGunWmsPendingAsync(record, task, domestic, plcWritable, noPlcReason,
                        plcHold, ex.Message, token);
                }
            }
            finally
            {
                stationLock.Release();
            }
        }

        /// <summary>WMS 接受扫码枪补发：更新台账确认数量，可写 PLC 时写合格。</summary>
        private async Task<ScanGunReportResult> HandleGunWmsAcceptedAsync(ISqlSugarClient db, ScanRecord record,
            TaskInfo task, WmsOperationReceipt receipt, bool domestic, bool plcWritable, string noPlcReason,
            bool plcHold, CancellationToken token)
        {
            record.processstatus = "补发成功";
            record.plcresult = 1;
            record.wmsconfirmedquantity = ToNullableInt(receipt.ConfirmedQuantity);
            record.wmsremainingquantity = ToNullableInt(receipt.RemainingQuantity);
            record.plcpending = plcWritable ? (plcHold ? 1 : 0) : -1;
            record.processmessage = "扫码枪补发成功，WMS已接受监管码" + (plcWritable
                ? (plcHold ? "，前序未完成，PLC合格结果暂缓" : "，PLC已收到合格结果")
                : "，" + noPlcReason);
            await db.Updateable(record)
                .UpdateColumns(x => new
                {
                    x.processstatus, x.processmessage, x.plcpending, x.plcresult,
                    x.wmsconfirmedquantity, x.wmsremainingquantity
                })
                .Where(x => x.id == record.id).ExecuteCommandAsync();

            if (record.wmsconfirmedquantity.HasValue && record.wmsremainingquantity.HasValue)
            {
                await DestackQuantityStore.UpdateWmsReceiptAsync(db, record.palletno ?? task.palletno,
                    record.wmsconfirmedquantity.Value, record.wmsremainingquantity.Value, token,
                    record.taskid ?? task.id);
                if (record.wmsremainingquantity == 0)
                    await DestackerFlowBusiness.TryAutoCloseInspectionAsync(db, record.palletno ?? task.palletno,
                        _logService, token);
            }

            if (plcWritable && !plcHold)
            {
                ScanReportResult write = await WritePlcResultAsync(record, 1, token);
                if (!write.Success)
                    return GunFail(write.Code, write.Message, task, domestic, record);
            }
            return GunSuccess(record, task, "补发", 1, domestic);
        }

        /// <summary>WMS 明确拒绝扫码枪补发：可写 PLC 时写不合格。</summary>
        private async Task<ScanGunReportResult> HandleGunWmsRejectedAsync(ScanRecord record, TaskInfo task,
            bool domestic, bool plcWritable, string noPlcReason, bool plcHold, string reason,
            CancellationToken token)
        {
            record.processstatus = "不合格";
            record.plcresult = 2;
            record.plcpending = plcWritable ? (plcHold ? 1 : 0) : -1;
            record.processmessage = reason + "，扫码枪补发失败" + (plcWritable
                ? (plcHold ? "，前序未完成，PLC不合格结果暂缓" : "，PLC已下发不合格分流")
                : "，" + noPlcReason);
            await SaveProcessStatusAsync(record);
            if (plcWritable && !plcHold)
                await WritePlcResultAsync(record, 2, token);
            return GunFail(422, record.processmessage, task, domestic, record);
        }

        /// <summary>WMS 未给出明确结论：可写 PLC 时先写不合格，后台按同一流水继续重发。</summary>
        private async Task<ScanGunReportResult> HandleGunWmsPendingAsync(ScanRecord record, TaskInfo task,
            bool domestic, bool plcWritable, string noPlcReason, bool plcHold, string reason,
            CancellationToken token)
        {
            record.processstatus = "待重发";
            record.plcresult = 2;
            record.plcpending = plcWritable ? (plcHold ? 1 : 0) : -1;
            record.processmessage = "扫码枪补发：WMS结果待确认（" + reason + "），后台将继续重发" + (plcWritable
                ? (plcHold ? "，前序未完成，PLC不合格结果暂缓" : "，PLC已下发不合格分流")
                : "，" + noPlcReason);
            await SaveProcessStatusAsync(record);
            if (plcWritable && !plcHold)
                await WritePlcResultAsync(record, 2, token);
            return GunFail(503, record.processmessage, task, domestic, record);
        }

        /// <summary>漏扫补箱：台账有缺口或已锁定时新增一条记录并计数，走现有 WMS 先行流程。</summary>
        private async Task<ScanGunReportResult> ProcessGunUploadAsync(ISqlSugarClient db,
            DestackQuantityRecord? ledger, TaskInfo task, string code, bool domestic, bool plcWritable,
            string noPlcReason, string sourceIp, int stationGroup, CancellationToken token)
        {
            if (ledger == null)
                return GunFail(409, "该托盘没有拆垛数量台账，无法漏扫补录，请走人工补发", task, domestic, action: "上传");
            // 只要 WMS 尚未上报完成计划数量，就允许继续补扫；WMS 已完成后不再新增记录。
            if (ledger.wmsreportsuccess == 1)
                return GunFail(409, "该托盘WMS上报已完成，无需补录", task, domestic, action: "上传");
            // 任务已结束时只补 WMS，不再累加任务/台账的已扫数量，避免破坏已结束任务的计划口径。
            bool countScan = task.status is not (8 or 9);

            ScanRecord record = new ScanRecord
            {
                stationgroup = stationGroup,
                palletno = task.palletno,
                taskid = task.id,
                recognitionstatus = "OK",
                productiondate = "0",
                productbatchno = "0",
                expirydate = "0",
                tracecode = domestic ? code : "0",
                internalcode = domestic ? "0" : code,
                sourceip = sourceIp,
                scansource = SourceGunUpload,
                receivedat = DateTime.Now,
                processstatus = "处理中",
                processmessage = "扫码枪漏扫补录，等待处理"
            };

            SemaphoreSlim stationLock = _stationLocks[stationGroup - 61];
            await stationLock.WaitAsync(token);
            try
            {
                ScanRecord? duplicate = await FindGunDuplicateAsync(db, task, stationGroup, code, domestic);
                if (duplicate != null)
                    return GunFail(409, "该" + (domestic ? "监管码" : "箱码") + "已上报成功，请勿重复扫描",
                        task, domestic, action: "上传");
                await db.Ado.BeginTranAsync();
                try
                {
                    record.id = await db.Insertable(record).ExecuteReturnBigIdentityAsync();
                    if (countScan)
                        await CountScanAsync(db, task, token);
                    await db.Ado.CommitTranAsync();
                }
                catch
                {
                    await db.Ado.RollbackTranAsync();
                    throw;
                }
            }
            finally
            {
                stationLock.Release();
            }

            ScanReportResult processed = await ProcessMatchedScanAsync(db, record, task, true, plcWritable,
                token, false);
            ScanRecord? latest = await db.Queryable<ScanRecord>().InSingleAsync(record.id) ?? record;
            return new ScanGunReportResult
            {
                Success = processed.Success,
                Code = processed.Code,
                Message = (plcWritable ? "" : noPlcReason + "；") + processed.Message,
                RecordId = record.id,
                Action = "上传",
                PalletNo = record.palletno,
                PlcResult = latest.plcresult,
                Mode = domestic ? "国内" : "国外",
                PlanQuantity = task.destackboxcount > 0 ? task.destackboxcount : task.boxcount,
                ScannedQuantity = task.visionscancount
            };
        }

        private static ScanGunReportResult GunSuccess(ScanRecord record, TaskInfo task, string action,
            int plcResult, bool domestic)
        {
            return new ScanGunReportResult
            {
                Success = true,
                Code = CodeSuccess,
                Message = record.processmessage ?? "",
                RecordId = record.id,
                Action = action,
                PalletNo = record.palletno ?? task.palletno,
                PlcResult = plcResult,
                Mode = domestic ? "国内" : "国外",
                PlanQuantity = task.destackboxcount > 0 ? task.destackboxcount : task.boxcount,
                ScannedQuantity = task.visionscancount
            };
        }

        private static ScanGunReportResult GunFail(int code, string message, TaskInfo? task = null,
            bool domestic = false, ScanRecord? record = null, string action = "")
        {
            return new ScanGunReportResult
            {
                Success = false,
                Code = code,
                Message = message,
                RecordId = record?.id ?? 0,
                Action = string.IsNullOrEmpty(action)
                    ? record?.scansource switch
                    {
                        SourceGunResend => "补发",
                        SourceGunUpload => "上传",
                        _ => ""
                    }
                    : action,
                PalletNo = record?.palletno ?? task?.palletno,
                PlcResult = record?.plcresult ?? 0,
                Mode = task == null ? "" : domestic ? "国内" : "国外",
                PlanQuantity = task == null ? 0 : task.destackboxcount > 0 ? task.destackboxcount : task.boxcount,
                ScannedQuantity = task?.visionscancount ?? 0
            };
        }
    }
}
