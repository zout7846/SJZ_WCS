using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Microsoft.Extensions.Configuration;
using Model.Dtos;
using Model.Entities;
using Model.Logs;
using Model.PLC;
using Model.RGV;
using Model.Tasks;
using Service.Protocol;
using SqlSugar;
using System.Text.Json;

namespace Service.Tasks
{
    /// <summary>
    /// 四台拆垛 PLC 共用的 2026-12-06 业务流程（flowversion=3）。
    /// 入盘与产品回复、拆垛出盘、空盘组入库三条业务都在本类按步骤推进；
    /// 子类只提供 <see cref="DestackerGroupProfile"/>，不再复制业务代码。
    /// </summary>
    public abstract class DestackerFlowBusiness : PlcBusinessBase
    {
        private const int FlowVersion = 3;

        // 扫码等网络响应时，本组轮询继续处理其他工位。键为本次接货任务号。
        private readonly Dictionary<long, (Task<RgvPickupCodes> Scan, CancellationToken Session)> _pickupScans = new();
        private readonly Dictionary<long, (Task<bool?> Receipt, CancellationToken Session)> _destackReports = new();
        private readonly Dictionary<long, (Task<WmsPalletResponse> Result, CancellationToken Session)> _palletQueries = new();
        // 每个出盘任务上一次读到的 PLC 已拆数量，用于数量变化留痕。
        private readonly Dictionary<long, int> _lastOutRemainders = new();
        // 出盘等待确认提示的节流时间，避免每轮写日志刷屏。
        private DateTime _lastCompleteWaitLog = DateTime.MinValue;
        // 安全门已打开的站群：报警只在打开瞬间记录一次，门关闭后移除。
        private readonly HashSet<int> _doorOpenGroups = new HashSet<int>();
        private readonly IConfiguration _configuration;

        protected DestackerGroupProfile Profile { get; }

        protected DestackerFlowBusiness(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic, IConfiguration configuration,
            DestackerGroupProfile profile)
            : base(db, plc, rgv, wms, logs, traffic, profile.GroupNo, profile.PlcCode)
        {
            Profile = profile;
            _configuration = configuration;

            for (int block = 0; block < profile.BlockCount; block++)
            {
                int left = profile.StationBases[block] * 100 + 5;
                int right = left + 1;

                // DB600 出库顶升位申请：每侧 16 字节，只有空闲、出盘请求、托盘号和申请标志。
                AddInboundRead(left, DestackerGroupProfile.InboundSideOffset(block, false));
                AddInboundRead(right, DestackerGroupProfile.InboundSideOffset(block, true));

                // DB600 产品信息申请：每侧 14 字节，托盘号 String[10] + 申请标志 Int。
                AddProductRequestRead(left, DestackerGroupProfile.ProductRequestSideOffset(block, false));
                AddProductRequestRead(right, DestackerGroupProfile.ProductRequestSideOffset(block, true));

                // DB600 拆垛完成出盘申请：每侧 22 字节。
                AddOutStation(left, DestackerGroupProfile.OutSideOffset(block, false));
                AddOutStation(right, DestackerGroupProfile.OutSideOffset(block, true));

                // DB500 产品信息：每侧 58 字节业务数据，收到标志在 +58。
                AddStationWrite(left, DestackerGroupProfile.ProductWriteSideOffset(block, false), 58);
                AddStationWrite(right, DestackerGroupProfile.ProductWriteSideOffset(block, true), 58);
            }

            // DB600 叠盘机空托盘组申请：每台 186 字节。
            for (int stack = 0; stack < 2; stack++)
                AddStackStation(profile.StationBases[0] * 100 + 7 + stack, DestackerGroupProfile.StackBlockStart(stack));
        }

        /// <summary>
        /// 流程一/二/三的工位入口：先推进本站已建任务，再按 PLC 实时申请接新任务。
        /// 左、右拆垛位各用一份 16 字节状态，不借用邻位状态。
        /// </summary>
        protected override async Task TickStationAsync(DestackerStationIo io, CancellationToken token)
        {
            if (await FlushPendingAsync(io.StationNo) || !PlcReady())
                return;
            // 本站群安全门打开时暂停本站群任务并报警，门关闭前不接新任务、不推进原任务。
            if (await PauseForSafetyDoorAsync(io, token))
                return;
            DestackerStationSetting? setting =
                await Db.Queryable<DestackerStationSetting>().FirstAsync(x => x.StationNo == io.StationNo);
            if (setting == null || !setting.Enabled)
                return;

            await EnsureCompleteConfirmedAsync(io, token);
            await TickNotificationAsync(io.StationNo, token);
            List<TaskInfo> active = await Db.Queryable<TaskInfo>().Where(x => x.stationno == io.StationNo && x.groupno == GroupNo
                && x.status != 8 && x.status != 9 && (x.businesstype != 2 || x.flowstep != 9))
                .OrderBy(x => x.id).ToListAsync();
            List<TaskInfo> inspections = new List<TaskInfo>();
            foreach (TaskInfo activeTask in active)
            {
                if (IsInspection(activeTask)) inspections.Add(activeTask);
            }
            TaskInfo? completedOut = await TickTransportAsync(io, setting, active, inspections, token);
            foreach (TaskInfo inspection in inspections)
            {
                if (completedOut?.palletno == inspection.palletno)
                    await CloseInspectionAfterOutAsync(inspection);
                if (inspection.status is not (6 or 8 or 9 or 10))
                    await AdvanceTaskAsync(inspection, () => ProcessInspectionAsync(inspection, token), token);
            }
            await TickProductReplyAsync(io, setting, active, token);
        }

        /// <summary>
        /// 站群安全门打开时自动暂停本站群任务并报警；返回 true 表示门仍打开，本轮不再推进业务。
        /// 门复位后自动恢复带安全门暂停标记的任务，人工暂停或异常任务不受影响。
        /// </summary>
        private async Task<bool> PauseForSafetyDoorAsync(DestackerStationIo io, CancellationToken token)
        {
            int block = Profile.BlockIndexForStation(io.StationNo);
            int stationGroup = Profile.StationBases[block];
            int offset = DestackerGroupProfile.SafetyDoorStatusOffset(block);
            short status = await ReadIntAsync(ReadDb(), offset, token);
            if (status == 0)
            {
                // 复位后自动恢复：按安全门暂停标记识别，服务重启后同样生效。
                int resumed = await ResumeSafetyDoorPausedAsync(stationGroup);
                if (_doorOpenGroups.Remove(stationGroup) || resumed > 0)
                {
                    WritePlcDetail(LogRiskLevel.Medium, "安全门",
                        stationGroup + "站群安全门已关闭，已自动恢复 " + resumed + " 条任务",
                        "DB600." + offset + "=0（关闭）；仅恢复带安全门暂停标记的任务", "");
                }
                return false;
            }

            int left = stationGroup * 100 + 5;
            int right = left + 1;
            List<TaskInfo> tasks = await Db.Queryable<TaskInfo>()
                .Where(x => x.groupno == GroupNo && (x.stationno == left || x.stationno == right)
                    && x.status != 6 && x.status != 8 && x.status != 9 && x.status != 10)
                .ToListAsync();
            foreach (TaskInfo task in tasks)
            {
                task.status = 6;
                task.lasterror = SafetyDoorPauseMark(stationGroup) + "，任务自动暂停；安全门复位后自动恢复";
                await SaveAsync(task);
            }
            if (_doorOpenGroups.Add(stationGroup))
            {
                WritePlcDetail(LogRiskLevel.High, "安全门报警",
                    stationGroup + "站群安全门已打开，已自动暂停 " + tasks.Count + " 条任务",
                    "DB600." + offset + "=" + status + "（1=打开）；恢复方式：安全门复位后自动恢复", "");
            }
            return true;
        }

        /// <summary>安全门暂停标记：暂停与自动恢复共用，避免误恢复人工暂停或异常任务。</summary>
        private static string SafetyDoorPauseMark(int stationGroup)
            => "★" + stationGroup + "站群安全门已打开";

        /// <summary>安全门复位后自动恢复本逻辑暂停的任务。</summary>
        private async Task<int> ResumeSafetyDoorPausedAsync(int stationGroup)
        {
            int left = stationGroup * 100 + 5;
            int right = left + 1;
            List<TaskInfo> paused = await Db.Queryable<TaskInfo>()
                .Where(x => x.groupno == GroupNo && (x.stationno == left || x.stationno == right) && x.status == 6)
                .ToListAsync();
            string mark = SafetyDoorPauseMark(stationGroup);
            List<TaskInfo> tasks = paused.FindAll(x =>
                x.lasterror != null && x.lasterror.StartsWith(mark, StringComparison.Ordinal));
            foreach (TaskInfo task in tasks)
            {
                task.status = 2;
                task.lasterror = "";
                await SaveAsync(task);
            }
            return tasks.Count;
        }

        /// <summary>
        /// RGV 任务下发成功后的 PLC 标志处理：入盘在此清本侧申请0，并只在本次执行的车辆对比区写1；
        /// 出盘/空盘组已在接单时清0，这里仅兜底再清一次。产品信息回复不发RGV，不写。
        /// </summary>
        protected override async Task SetPlcTaskDispatchFlagAsync(TaskInfo task, CancellationToken token)
        {
            try
            {
                if (task.businesstype == 1)
                {
                    if (task.source == "PLC产品申请") return;
                    DestackerStationIo? io = FindInboundStation(task.stationno);
                    if (io != null)
                    {
                        // DB600 入盘申请由 PLC 上报1；WCS 接受并向 RGV 下发任务后清本侧申请0。
                        // 跨侧分配时原申请侧也残留申请0，但只清托盘号完全相同的那一侧，不会清另一侧新申请。
                        await ClearInboundRequestAsync(io.StationNo, task.palletno, token);
                        await ClearInboundRequestAsync(SiblingInboundStationNo(io.StationNo), task.palletno, token);
                        // DB500 只写本次执行车辆的对比区并置收到标志1，PLC 接收后自行清0。
                        await WriteRgvCompareAsync(task, token);
                    }
                }
                else if (task.businesstype == 2)
                {
                    // DB600 出盘申请标志（+20）接单时已清0，下发成功后兜底再清一次。
                    await BusinessIo(task.stationno, 2).ClearOutAsync(task.palletno, token);
                }
                else if (task.businesstype == 3)
                {
                    // DB600 空盘组申请标志（+184）接单时已清0，下发成功后兜底再清一次。
                    await BusinessIo(task.stationno, 3).ClearStackAsync(task.palletno, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                ReportAlarm(task, "RGV已下发，但DB600/DB500任务标志写入失败：" + ex.Message);
            }
        }

        /// <summary>仅给本任务使用的 RGV 写对比状态：托盘号 + 异常类型/状态 + 收到标志1。</summary>
        private async Task WriteRgvCompareAsync(TaskInfo task, CancellationToken token)
        {
            int index = Profile.RgvIndex(task.rgvno);
            byte[] data = new byte[18];
            S7Codec.WriteString(data, 0, task.palletno, 10);
            S7Codec.WriteInt16(data, 12, 0);
            S7Codec.WriteInt16(data, 14, 0);
            S7Codec.WriteInt16(data, 16, 1);
            PlcWriteResult write = await Plc.WriteDbAsync(PlcCode, WriteDb(),
                DestackerGroupProfile.RgvCompareOffset(index), data, token);
            if (!write.Success) throw new IOException("写入RGV对比状态失败：" + write.ErrorMessage);
        }

        /// <summary>读取本侧 DB600 拆垛完成申请：PLC 发送托盘号和申请标志 1 表示本托已拆完。</summary>
        private async Task<DestackerCompleteRequest> ReadCompleteRequestAsync(int station, CancellationToken token)
        {
            int block = Profile.BlockIndexForStation(station);
            bool right = DestackerGroupProfile.IsRightSide(station);
            int offset = DestackerGroupProfile.CompleteRequestSideOffset(block, right);
            byte[] data = await ReadAsync(ReadDb(), offset, 14, token);
            return new DestackerCompleteRequest
            {
                PalletNo = S7Codec.ReadPalletNo(data, 0),
                RequestFlag = S7Codec.ReadInt16(data, 12)
            };
        }

        /// <summary>清本侧拆垛完成申请标志，表示 WCS 已接收该申请。</summary>
        private async Task ClearCompleteRequestAsync(int station, CancellationToken token)
        {
            int block = Profile.BlockIndexForStation(station);
            bool right = DestackerGroupProfile.IsRightSide(station);
            int offset = DestackerGroupProfile.CompleteRequestSideOffset(block, right) + 12;
            PlcWriteResult write = await Plc.WriteDbAsync(PlcCode, ReadDb(), offset, new byte[] { 0, 0 }, token);
            if (!write.Success) throw new IOException("清拆垛完成申请标志失败：" + write.ErrorMessage);
        }

        /// <summary>
        /// 出盘前置条件：DB500 拆垛完成确认已写。
        /// 一期整拆在拆垛完成时就写确认并放行托盘去叠盘机，此时拆垛检验可能尚未结单；
        /// 零拆和其他期仍要求检验结单后再出盘。没有检验记录的托盘（历史/手工建单）不阻塞。
        /// </summary>
        private async Task<bool> CompleteConfirmedAsync(int station, string palletNo)
        {
            TaskInfo? inspection = await Db.Queryable<TaskInfo>()
                .Where(x => x.palletno == palletNo && x.stationno == station
                    && x.businesstype == PlcTaskBusiness.DestackInspection)
                .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
            if (inspection == null) return true;
            if (inspection.completeconfirmed != 1) return false;
            // 一期整拆：确认已写即可出盘，拆垛位靠检验任务未结单来锁定，结单后才释放。
            if (inspection.groupno == 1 && inspection.wholepallet == 1) return true;
            return inspection.status == 8;
        }

        /// <summary>
        /// 向 DB500 写拆垛完成上位机确认信号 1 和收到标志位 1，清 DB600 申请标志；
        /// 一期整拆在扫码结单前调用（托盘先出盘），其余情况在检验结单后调用。
        /// 每个任务只写一次，由 completeconfirmed 标记。
        /// </summary>
        private async Task EnsureCompleteConfirmedAsync(DestackerStationIo io, CancellationToken token)
        {
            TaskInfo? task = await Db.Queryable<TaskInfo>()
                .Where(x => x.stationno == io.StationNo && x.groupno == GroupNo
                    && x.businesstype == PlcTaskBusiness.DestackInspection
                    && x.status == 8 && x.completeconfirmed == 0)
                .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
            if (task == null) return;

            // PLC 仍保持本托申请才确认；托盘已换或无申请时不写，避免确认到下一托。
            DestackerCompleteRequest request = await ReadCompleteRequestAsync(io.StationNo, token);
            if (request.RequestFlag != 1 || request.PalletNo != task.palletno) return;
            await WriteCompleteConfirmAsync(task, token);
        }

        /// <summary>写 DB500 拆垛完成确认并标记 completeconfirmed，完成本次 PLC 握手。</summary>
        private async Task WriteCompleteConfirmAsync(TaskInfo task, CancellationToken token)
        {
            int block = Profile.BlockIndexForStation(task.stationno);
            bool right = DestackerGroupProfile.IsRightSide(task.stationno);
            int confirmOffset = DestackerGroupProfile.CompleteConfirmOffset(block, right);
            byte[] payload = new byte[4];
            S7Codec.WriteInt16(payload, 0, 1); // 拆垛完成上位机确认信号：固定 1
            S7Codec.WriteInt16(payload, 2, 1); // 拆垛完成收到标志位
            PlcWriteResult write = await Plc.WriteDbAsync(PlcCode, WriteDb(), confirmOffset, payload, token);
            if (!write.Success) throw new IOException("写入拆垛完成上位机确认失败：" + write.ErrorMessage);

            // 确认写入成功后清 DB600 申请标志，完成本次握手；清标志失败下一轮由确认标记兜底。
            try { await ClearCompleteRequestAsync(task.stationno, token); }
            catch (Exception ex) { ReportAlarm(task, "拆垛完成确认已写，但清申请标志失败：" + ex.Message); }

            await Db.Updateable<TaskInfo>().SetColumns(x => x.completeconfirmed == 1)
                .Where(x => x.id == task.id).ExecuteCommandAsync();
            task.completeconfirmed = 1;
            WritePlcDetail(LogRiskLevel.Low, "拆垛完成确认",
                "托盘 " + task.palletno + " 写 DB500 确认信号 1 和收到标志 1"
                    + (task.status == 8 ? "（结单后）" : "（整拆先出盘，拆垛位锁定至扫码结单）"),
                "确认偏移=" + confirmOffset + "，确认信号=1，收到标志=1", task.palletno);
        }

        private async Task<TaskInfo?> TickTransportAsync(DestackerStationIo io, DestackerStationSetting setting,
            List<TaskInfo> active, List<TaskInfo> inspections, CancellationToken token)
        {
            TaskInfo? transfer = FindTransferTask(active);
            if (transfer != null)
            {
                await AdvanceStationTaskAsync(transfer, io, setting, token);
                return null;
            }

            // 搬运完成后优先确认该次申请，避免PLC仍保持原标志时重复接单。
            TaskInfo? acknowledgement = FindAcknowledgementTask(active);
            if (acknowledgement != null)
            {
                if (acknowledgement.status == 6 && acknowledgement.businesstype == 2)
                {
                    DestackerOutRequest current = await BusinessIo(io.StationNo, 2).ReadOutAsync(token);
                    if (!current.RequestOut || current.PalletNo != acknowledgement.palletno)
                        acknowledgement.status = 2;
                }
                await AdvanceStationTaskAsync(acknowledgement, io, setting, token);
                return acknowledgement.businesstype == 2 && acknowledgement.flowstep is 9 or 100
                    ? acknowledgement : null;
            }

            DestackerOutRequest outRequest = await BusinessIo(io.StationNo, 2).ReadOutAsync(token);
            // PLC 必须先收到 DB500 拆垛完成确认才发请求出；提前上报时在这里等待，不建出盘任务。
            if (outRequest.RequestOut && !string.IsNullOrWhiteSpace(outRequest.PalletNo)
                && !await CompleteConfirmedAsync(io.StationNo, outRequest.PalletNo))
            {
                if (DateTime.Now - _lastCompleteWaitLog > TimeSpan.FromSeconds(30))
                {
                    _lastCompleteWaitLog = DateTime.Now;
                    WritePlcDetail(LogRiskLevel.Medium, "出盘等待",
                        "等待DB500拆垛完成确认后再处理出盘请求",
                        "托盘=" + outRequest.PalletNo + "；PLC已上报请求出，但拆垛检验未结单或确认未写",
                        outRequest.PalletNo);
                }
                return null;
            }
            // 新申请必须PLC上报标志1；接单后标志由WCS清0，已有任务只按请求位和托盘号继续推进。
            bool hasOut = outRequest.RequestOut && outRequest.RequestFlag == 1 && !string.IsNullOrWhiteSpace(outRequest.PalletNo);
            string? outPallet = outRequest.RequestOut ? outRequest.PalletNo : null;
            await CloseWithdrawnRequestsAsync(active, 2, outPallet);
            TaskInfo? pendingOut = outRequest.RequestOut && !string.IsNullOrWhiteSpace(outRequest.PalletNo)
                ? FindOutboundTask(active, outRequest.PalletNo) : null;
            if (await CanAcceptRequestAsync(io.StationNo, 2, outPallet) && (hasOut || pendingOut != null))
            {
                TaskInfo? outbound = pendingOut;
                bool emptyConfirmed = HasEmptyConfirmed(inspections, outRequest.PalletNo);
                if (outbound == null)
                {
                    outbound = NewTask(io.StationNo, 2, "PLC拆垛出盘", outRequest.PalletNo);
                    outbound.rgvno = setting.RgvCode;
                    outbound.pickupstation = io.StationNo;
                    outbound.exceptionstation = RequireExceptionStation(setting);
                    // 零拆回库要沿用原出库任务号：PLC 出盘申请不携带，按同托盘最近一次已识别任务回填，
                    // 否则回库时会一直按托盘重查出库任务，出库任务已结案就打不通。
                    TaskInfo? previousWms = await Db.Queryable<TaskInfo>()
                        .Where(x => x.groupno == GroupNo && x.palletno == outRequest.PalletNo
                            && x.wmsoutboundtaskid > 0 && x.createtime >= DateTime.Now.AddDays(-1))
                        .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
                    if (previousWms != null)
                    {
                        outbound.wmsoutboundtaskid = previousWms.wmsoutboundtaskid;
                        outbound.wmsunit = previousWms.wmsunit;
                        if (string.IsNullOrWhiteSpace(outbound.orderno))
                            outbound.orderno = previousWms.orderno;
                    }
                    if (emptyConfirmed)
                        outbound.zeroremainderstate = EmptyPalletConfirmed;
                    outbound.flowstep = 1;
                    await Db.Insertable(outbound).ExecuteCommandAsync();
                    WritePlcTrigger("PLC 出盘申请触发拆垛出盘", io.StationNo, outRequest.PalletNo);
                }
                int confirmedFullCount = inspections.Where(x => x.palletno == outRequest.PalletNo)
                    .Select(x => x.boxcount).FirstOrDefault(x => x > 0);
                if (outRequest.WholePallet == 2 && confirmedFullCount > 0
                    && outRequest.DestackedBoxes >= confirmedFullCount
                    && emptyConfirmed && outbound.status == 6 && outbound.flowstep == 1 && outbound.zeroremainderstate == 1)
                {
                    outbound.zeroremainderstate = EmptyPalletConfirmed;
                    outbound.status = 2;
                }
                await AdvanceStationTaskAsync(outbound, io, setting, token);
                return null;
            }

            // 顶升位有货时按空闲拆垛位分配，不再固定左右一对一：
            // 申请侧（PLC 申请所在块）空闲就由申请侧接货；申请侧忙、同组另一侧空闲时，才把这托改分给空闲拆垛位。
            DestackerStationState state = await io.ReadAsync(token);
            DestackerStationState? siblingState = await ReadSiblingInboundAsync(io.StationNo, token);
            string ownPallet = RequestedPallet(state);
            string siblingPallet = RequestedPallet(siblingState);
            // 撤回判断同时看同组两个顶升位的申请，避免把刚跨侧分配的任务当成被PLC撤回。
            await CloseWithdrawnRequestsAsync(active, 1,
                ownPallet.Length > 0 ? ownPallet : null, siblingPallet.Length > 0 ? siblingPallet : null);

            // 待接货任务：托盘仍在本组任一侧顶升位申请中就继续推进，不要求申请必须落在本侧。
            TaskInfo? inTask = active.FirstOrDefault(x => x.businesstype == 1 && x.source != "PLC产品申请"
                && x.status != 9 && x.flowstep == 4
                && (x.palletno == ownPallet || x.palletno == siblingPallet));
            string? inPallet = inTask?.palletno;
            if (inPallet == null && ownPallet.Length > 0) inPallet = ownPallet;
            // 跨侧分配：只在申请侧（兄弟拆垛位）确实不空闲时接手，申请侧空闲时优先由它自己接货。
            if (inPallet == null && ownPallet.Length == 0 && siblingPallet.Length > 0
                && siblingState != null && !siblingState.Idle
                && !active.Any(x => x.businesstype == 1 && x.source != "PLC产品申请" && x.flowstep is >= 4 and <= 8))
                inPallet = siblingPallet;

            if (await CanAcceptRequestAsync(io.StationNo, 1, inPallet) && state.Idle
                && !string.IsNullOrWhiteSpace(inPallet))
            {
                if (inTask != null) await AdvanceStationTaskAsync(inTask, io, setting, token);
                else
                {
                    // 人工强制结束的入盘申请仍被 PLC 保持时只清申请标志，避免立刻重建同一托盘任务。
                    TaskInfo? last = await Db.Queryable<TaskInfo>()
                        .Where(x => x.groupno == GroupNo && x.stationno == io.StationNo && x.businesstype == 1
                            && x.source == "PLC拆垛入盘" && x.palletno == inPallet)
                        .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
                    if (last != null && last.status == 8
                        && last.lasterror.StartsWith("人工干预：", StringComparison.Ordinal)
                        && last.updatetime >= DateTime.Now.AddMinutes(-5))
                    {
                        // 申请可能落在同组另一侧；只有托盘号完全一致的申请才清0。
                        await ClearInboundRequestAsync(io.StationNo, inPallet, token);
                        await ClearInboundRequestAsync(SiblingInboundStationNo(io.StationNo), inPallet, token);
                    }
                    else if (await AcceptInboundAsync(io, setting, inPallet, token) && inPallet != ownPallet)
                        WritePlcDetail(LogRiskLevel.Low, "顶升位分配",
                            "顶升位托盘 " + inPallet + " 按空闲拆垛位分配到 " + io.StationNo,
                            "本侧拆垛位空闲；申请来自同组另一侧顶升位 " + SiblingInboundStationNo(io.StationNo)
                                + "（申请侧忙时不再固定等待原侧）", inPallet);
                }
            }
            return null;
        }

        private async Task CloseWithdrawnRequestsAsync(List<TaskInfo> active, int businessType, string? palletNo,
            string? otherPalletNo = null)
        {
            foreach (TaskInfo task in active)
            {
                if (task.businesstype != businessType || task.status == 10 || task.vehicleassigned
                    || task.palletno == palletNo || task.palletno == otherPalletNo)
                    continue;
                bool stepMatches = businessType == 1 ? task.flowstep == 4 : task.flowstep is 1 or 3;
                if (!stepMatches) continue;
                _palletQueries.Remove(task.id);
                task.status = 9;
                task.flowstep = 102;
                task.lasterror = "PLC 已撤回或替换搬运申请";
                await SaveAsync(task);
            }
        }

        private async Task AdvanceStationTaskAsync(TaskInfo task, DestackerStationIo io, DestackerStationSetting setting,
            CancellationToken token)
        {
            RequireCurrentVersion(task);
            if (task.pickupfault != 0)
            {
                await ProcessPickupFaultAsync(task, token);
                return;
            }
            if (task.status is 6 or 10) return;
            await AdvanceTaskAsync(task, async () =>
            {
                if (await HandleRgvResendAsync(task, task.businesstype == 1 ? task.flowstep == 5 : task.flowstep == 4,
                    task.flowstep is 7 or 52, token)) return;
                if (task.flowstep is 51 or 52) await ProcessMismatchAsync(task, token);
                else if (task.businesstype == 2) await ProcessOutAsync(task, token);
                else await ProcessInboundAsync(task, io, setting, token);
            }, token);
        }

        private static bool IsInspection(TaskInfo task)
            => task.businesstype == PlcTaskBusiness.DestackInspection
                || task.businesstype == 1 && task.flowstep is 9 or >= 91 and <= 97;

        private async Task TickProductReplyAsync(DestackerStationIo io, DestackerStationSetting setting,
            List<TaskInfo> active, CancellationToken token)
        {
            DestackerProductRequest request = await ProductRequest(io.StationNo).ReadProductRequestAsync(token);
            foreach (TaskInfo old in active)
            {
                if (old.source != "PLC产品申请" || old.flowstep is < 110 or > 112 || old.status == 10)
                    continue;
                if (request.RequestFlag == 1 && old.palletno == request.PalletNo) continue;
                _palletQueries.Remove(old.id);
                old.status = 9;
                old.lasterror = "PLC 已撤回或替换产品信息申请";
                await SaveAsync(old);
            }

            TaskInfo? reply = FindProductReplyTask(active);
            if (reply == null)
            {
                if (request.RequestFlag != 1) return;
                if (string.IsNullOrWhiteSpace(request.PalletNo))
                {
                    // 托盘号为空属于 PLC 侧滞留或未写完的申请，清掉申请标志，避免阻塞下一托正常申请。
                    await ProductRequest(io.StationNo).ClearProductRequestAsync(request.PalletNo, token);
                    WritePlcTrigger("清除无托盘号的产品信息申请", io.StationNo, "");
                    return;
                }
                // PLC 出盘后可能仍保留旧托盘的申请标志：托盘已不在本工位且无活动任务时直接清掉，
                // 不再新建“PLC产品申请”任务重复查询 WMS。
                if (!await IsPalletAtStationAsync(io.StationNo, request.PalletNo, active, token))
                {
                    await ProductRequest(io.StationNo).ClearProductRequestAsync(request.PalletNo, token);
                    WritePlcTrigger("忽略滞留产品信息申请", io.StationNo, request.PalletNo);
                    return;
                }
                // 产品区里已经是本托数据（上一轮已回复过），PLC 重复申请时只清申请标志，
                // 不再重复写产品数据、不再重复置收到标志，避免 PLC 不二次清零把产品区锁死。
                if (string.Equals(await ProductWriter(io.StationNo).ReadPalletNoAsync(token), request.PalletNo,
                        StringComparison.Ordinal))
                {
                    await ProductRequest(io.StationNo).ClearProductRequestAsync(request.PalletNo, token);
                    WritePlcTrigger("重复产品信息申请直接确认", io.StationNo, request.PalletNo);
                    return;
                }
                // 人工强制结束的原申请仍被 PLC 保持时只清申请标志，避免立刻重建任务继续查询 WMS。
                TaskInfo? last = await Db.Queryable<TaskInfo>()
                    .Where(x => x.groupno == GroupNo && x.stationno == io.StationNo && x.businesstype == 1
                        && x.source == "PLC产品申请" && x.palletno == request.PalletNo)
                    .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
                if (last != null && last.status == 8 && last.lasterror.StartsWith("人工干预：", StringComparison.Ordinal)
                    && last.updatetime >= DateTime.Now.AddMinutes(-3))
                {
                    await ProductRequest(io.StationNo).ClearProductRequestAsync(request.PalletNo, token);
                    return;
                }
                // 本站群上一托拆垛检验还没结单（扫码上报未完成计划数）时锁定拆垛位：
                // 先不回复新产品信息，避免 PLC 提前开始另一侧拆垛，把视觉扫码串到上一托台账。
                if (await ActiveDestacks(Db, GroupNo, io.StationNo / 100)
                        .AnyAsync(x => x.businesstype == PlcTaskBusiness.DestackInspection
                            && x.palletno != request.PalletNo))
                {
                    return;
                }
                reply = NewTask(io.StationNo, 1, "PLC产品申请", request.PalletNo);
                reply.orderno = setting.OrderNo;
                reply.flowstep = 110;
                reply.id = await Db.Insertable(reply).ExecuteReturnBigIdentityAsync();
                WritePlcTrigger("PLC 产品信息申请触发查询", io.StationNo, request.PalletNo);
            }

            if (reply.status is 6 or 10) return;
            RequireCurrentVersion(reply);
            await AdvanceTaskAsync(reply, () => ProcessProductReplyAsync(reply, setting, token), token);
        }

        /// <summary>托盘是否仍在本工位；用于识别 PLC 出盘后滞留的产品信息申请。</summary>
        private async Task<bool> IsPalletAtStationAsync(int stationNo, string palletNo,
            List<TaskInfo> active, CancellationToken token)
        {
            if (active.Any(x => x.palletno == palletNo)) return true;
            int offset = StationPalletOffset(stationNo);
            if (offset > 0)
            {
                byte[] data = await ReadAsync(ReadDb(), offset, 12, token);
                if (S7Codec.ReadString(data, 0, 10) == palletNo) return true;
            }
            // PLC 与工位托盘号刷新可能有时序差：只对“刚入盘完成”的同托任务留 90 秒等待窗口。
            // 出盘/空盘组任务刚完成说明托盘已经离开本工位，不能用它判定托盘还在，否则 PLC 残留的
            // 旧托盘申请会被当成新申请，重复建一条“PLC产品申请”任务。
            DateTime since = DateTime.Now.AddSeconds(-90);
            return await Db.Queryable<TaskInfo>().AnyAsync(x => x.groupno == GroupNo
                && x.stationno == stationNo && x.palletno == palletNo
                && x.status == 8 && x.updatetime >= since
                && x.businesstype == 1 && x.source == "PLC拆垛入盘");
        }

        /// <summary>DB600 工位托盘号偏移：642 起每工位 12 字节，顺序 6101/6102/6103/6105/6106/6107/6108。</summary>
        private int StationPalletOffset(int stationNo)
        {
            int order = (stationNo % 100) switch
            {
                1 => 0, 2 => 1, 3 => 2, 5 => 3, 6 => 4, 7 => 5, 8 => 6, _ => -1
            };
            if (order < 0) return -1;
            // 块序号必须按站群（61/62、63/64…）取，不能拿 PLC 组号当块号：
            // 否则同一 PLC 的第二个站群会读错托盘区，PLC3/PLC4 还会算出超出 DB600 长度的地址。
            return DestackerGroupProfile.PickPalletOffset(Profile.BlockIndexForStation(stationNo)) + order * 12;
        }

        private async Task CloseInspectionAfterOutAsync(TaskInfo inspection)
        {
            if (inspection.status == 10 || inspection.flowstep is 94 or 97) return;
            if (inspection.flowstep == 96)
            {
                // 已核对的原始数量和扫码可继续回报，PLC 此时已完成本托的出盘握手。
                inspection.flowstep = 97;
            }
            else if (inspection.flowstep == 93 && inspection.inspectionresult == 1)
            {
                await FinishInspectionAsync(inspection, "WMS 已确认出盘后的拆垛实绩");
            }
            else if (inspection.groupno == 1 && inspection.wholepallet == 1)
            {
                // 一期整拆新流程：空托盘已先去叠盘机，拆垛检验还要等扫码上报完成计划数才能结单。
                // 这里保持任务原步骤继续等待，不能按“已出盘”提前转人工核对，否则会过早释放拆垛位。
                return;
            }
            else
            {
                inspection.status = 9;
                inspection.lasterror = "PLC 已完成出盘，拆垛检验待人工核对";
                ReportAlarm(inspection, inspection.lasterror);
            }
            await SaveAsync(inspection);
        }

        /// <summary>
        /// 四项数量一致（计划、PLC已拆、已扫码、WMS上传）时自动结单：
        /// 正常核对满足直接结单；人工核验期间数据补齐后也由后台复检自动结单，无需人工点击。
        /// 只做数据库收口，不写 PLC；DB500 拆垛完成确认由站群轮询补写（一期整拆在拆垛完成时已提前写入）。
        /// </summary>
        public static async Task<bool> TryAutoCloseInspectionAsync(ISqlSugarClient db, string? palletNo,
            ILogService? logs, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return false;
            TaskInfo? task = await db.Queryable<TaskInfo>()
                .Where(x => x.palletno == palletNo && x.businesstype == PlcTaskBusiness.DestackInspection
                    && (x.status == 6 || x.status == 9)
                    && (x.flowstep == 92 || x.flowstep == 93 || x.flowstep == 95))
                .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
            if (task == null) return false;
            if (task.status == 10 || task.flowstep is 94 or 97) return false;

            // 与拆垛数量核对保持同一取数口径：台账优先，任务字段兜底。
            DestackQuantityRecord? ledger = await DestackQuantityStore.GetAsync(db, palletNo);
            int planned = ledger?.planquantity > 0 ? ledger.planquantity : task.destackboxcount;
            if (planned <= 0) return false;
            int destacked = ledger?.plcdestackedquantity > 0
                ? ledger.plcdestackedquantity : task.actualdestackcount;
            int scanned = ledger != null && ledger.scannedquantity > 0
                ? ledger.scannedquantity : task.visionscancount;

            int confirmed;
            int remaining;
            bool uploaded;
            if (task.wmsscanrequired)
            {
                confirmed = ledger?.wmsconfirmedquantity ?? 0;
                remaining = ledger?.wmsremainingquantity ?? -1;
                // 台账还没有回执时回退到扫码记录里的最新回执。
                if (ledger == null || ledger.wmsconfirmedquantity == null)
                {
                    ScanRecord? receipt = await db.Queryable<ScanRecord>()
                        .Where(x => x.palletno == palletNo && x.receivedat >= task.createtime
                            && (x.processstatus == "发送成功" || x.processstatus == "补发成功")
                            && x.wmsconfirmedquantity != null)
                        .OrderBy(x => x.wmsconfirmedquantity, OrderByType.Desc)
                        .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
                    confirmed = receipt?.wmsconfirmedquantity ?? 0;
                    remaining = receipt?.wmsremainingquantity ?? -1;
                }
                uploaded = confirmed == planned && remaining == 0;
            }
            else
            {
                // 国外模式按数量汇总上报，台账标记上报成功即视为上传完成。
                confirmed = planned;
                remaining = 0;
                uploaded = ledger != null && ledger.wmsreportsuccess == 1;
            }

            // 四项必须完全一致才结单；任一不等都继续留人工核验。
            if (destacked != planned || scanned != planned || !uploaded) return false;

            string message = "自动复检完成：计划" + planned + "，已拆" + destacked + "，已扫" + scanned
                + "，WMS" + (task.wmsscanrequired ? "确认" + confirmed : "上传完成")
                + "，剩余" + remaining;
            int updated = await db.Updateable<TaskInfo>()
                .SetColumns(x => x.status == 8)
                .SetColumns(x => x.flowstep == 100)
                .SetColumns(x => x.inspectionresult == (short)1)
                .SetColumns(x => x.actualdestackcount == destacked)
                .SetColumns(x => x.visionscancount == scanned)
                .SetColumns(x => x.lasterror == message)
                .SetColumns(x => x.updatetime == DateTime.Now)
                .Where(x => x.id == task.id && (x.status == 6 || x.status == 9))
                .ExecuteCommandAsync();
            if (updated == 0) return false;

            // 与人工核对结单保持一致：同步台账的计划/已拆/已扫数量和 WMS 上报完成标记。
            await DestackQuantityStore.SetPlcQuantityAsync(db, palletNo, task.stationno, task.id,
                destacked, planned, scanned, token);
            if (task.wmsscanrequired)
                await DestackQuantityStore.UpdateWmsReceiptAsync(db, palletNo, confirmed, remaining, token, task.id);
            else
                await DestackQuantityStore.MarkWmsReportedAsync(db, palletNo, token, task.id);
            logs?.WritePlc(LogRiskLevel.Medium, "PLC/PLC" + task.groupno, "自动复检",
                message, detail: "人工核验期间四项数量一致，自动结单", target: palletNo);
            return true;
        }

        private async Task<bool> AcceptInboundAsync(DestackerStationIo io, DestackerStationSetting setting, string palletNo,
            CancellationToken token)
        {
            int pickupStation = await FindPickupStationAsync(io.StationNo, palletNo, token);
            if (pickupStation == 0) return false;

            // 同站群两个拆垛位共用顶升位，同一托盘已有未结束的入盘或出盘任务时只处理原任务。
            int stationGroupStart = io.StationNo / 100 * 100;
            if (await Db.Queryable<TaskInfo>().AnyAsync(x => x.groupno == GroupNo
                && (x.stationno == stationGroupStart + 5 || x.stationno == stationGroupStart + 6)
                && x.palletno == palletNo && x.status != 8 && x.status != 9
                && (x.businesstype == 1 && x.source != "PLC产品申请" && x.flowstep >= 4 && x.flowstep <= 8
                    || x.businesstype == 2 && x.vehicleassigned))) return false;

            TaskInfo inbound = NewTask(io.StationNo, 1, "PLC拆垛入盘", palletNo);
            inbound.orderno = setting.OrderNo;
            inbound.rgvno = setting.RgvCode;
            inbound.pickupstation = pickupStation;
            inbound.targetstation = io.StationNo;
            inbound.exceptionstation = RequireExceptionStation(setting);
            inbound.flowstep = 4;
            await Db.Insertable(inbound).ExecuteCommandAsync();
            WritePlcTrigger("PLC 入盘申请触发拆垛入盘", io.StationNo, palletNo);
            return true;
        }

        /// <summary>
        /// 流程一：顶升位来托 → 核对接货 → 写产品及拆垛数量 → 送货 → 拆垛检验/扫码 → WMS 实绩 → PLC 合格或不合格。
        /// 步骤 4/5 只接货，步骤 6 才写产品并送货，步骤 8 生成拆垛检验任务。
        /// </summary>
        private async Task ProcessInboundAsync(TaskInfo task, DestackerStationIo io,
            DestackerStationSetting setting, CancellationToken token)
        {
            switch (task.flowstep)
            {
                case 4: // 发接货命令前复核顶升位申请和本侧空闲。DB600.DBX2.1 为 RGV/PLC 交互，WCS 不判定。
                    DestackerStationState state = await io.ReadAsync(token);
                    // 顶升位有货按空闲拆垛位分配，申请也可能落在同组另一侧，两侧都要认。
                    bool requested = state.RequestFlag == 1 && state.LiftPalletNo == task.palletno;
                    if (!requested)
                    {
                        DestackerStationState? sibling = await ReadSiblingInboundAsync(io.StationNo, token);
                        requested = sibling != null && sibling.RequestFlag == 1 && sibling.LiftPalletNo == task.palletno;
                    }
                    if (!state.Idle || !requested)
                        throw new InvalidOperationException(state.Idle
                            ? "等待原托盘申请（顶升位已换托或PLC已撤回）"
                            : "等待本侧拆垛位空闲");
                    if (!await CanUseRgvAsync(task)) return;
                    int pickupStation = await FindPickupStationAsync(task.stationno, task.palletno, token);
                    if (pickupStation == 0)
                        throw new InvalidOperationException("等待本站群顶升位出现任务托盘");
                    // 尚未发布接货，按当前实物位置更新来源，兼容部署前已排队的任务。
                    task.pickupstation = pickupStation;
                    await SendRgvAsync(task, task.stationno, false, 5, token);
                    break;
                case 5: // 接货后核对任务托盘号、DB22 条码、TCP 条码。
                    await VerifyPickupAsync(task, token);
                    break;
                case 6: // 2026-12-06 接货核验已完成，PLC可能已把出库申请清0；按已核验的实物继续写产品并送货。
                    await PrepareInboundDeliveryAsync(task, setting, token);
                    await SendRgvAsync(task, task.stationno, true, 7, token);
                    break;
                case 7: // 只等 RGV 实际送达拆垛位，不再读进盘完成位。
                    if (!await Traffic.IsDeliveredAsync(task, token))
                        throw new InvalidOperationException("等待RGV送达拆垛位");
                    await ClearRgvCommandAsync(task, true, token);
                    task.vehicleassigned = false;
                    task.flowstep = 8;
                    break;
                case 8: // 入盘申请属于顶升位；送达后清本侧及原申请侧申请 Int，PLC已换的新申请保持不动。
                    await ClearInboundRequestAsync(io.StationNo, task.palletno, token);
                    await ClearInboundRequestAsync(SiblingInboundStationNo(io.StationNo), task.palletno, token);
                    TaskInfo inspection = NewTask(task.stationno, PlcTaskBusiness.DestackInspection, "PLC拆垛检验", task.palletno);
                    inspection.flowstep = 9;
                    inspection.parenttaskid = task.id;
                    inspection.orderno = task.orderno;
                    inspection.productinfo = task.productinfo;
                    inspection.pallettype = task.pallettype;
                    inspection.wholepallet = task.wholepallet;
                    inspection.boxcount = task.boxcount;
                    inspection.destackboxcount = task.destackboxcount;
                    inspection.wmsoutboundtaskid = task.wmsoutboundtaskid;
                    inspection.wmsconfirmedquantity = task.wmsconfirmedquantity;
                    inspection.wmsscanrequired = task.wmsscanrequired;
                    inspection.wmsunit = task.wmsunit;
                    inspection.plcdata = task.plcdata;
                    await CompleteWithFollowUpAsync(task, inspection);
                    break;
                default:
                    throw new InvalidOperationException("未知入盘步骤 " + task.flowstep);
            }
        }

        private async Task ProcessInspectionAsync(TaskInfo task, CancellationToken token)
        {
            RequireCurrentVersion(task);
            switch (task.flowstep)
            {
                case 9: // 同站群两个工位共用视觉上报，一次只发布一托。
                    if (await ActiveDestacks(Db, GroupNo, task.stationno / 100).AnyAsync(x => x.id != task.id))
                        throw new InvalidOperationException("等待本站群上一托完成拆垛检验");
                    // 不主动写产品信息：等 PLC 发起产品信息申请，由“PLC产品申请”任务回复；
                    // 确认 DB500 已是本托数据且收到标志已被 PLC 清 0 后，才进入拆垛数量核对。
                    await RequireProductSlotAsync(task, token);
                    DestackerProductWriter writer = ProductWriter(task.stationno);
                    if (!string.Equals(await writer.ReadPalletNoAsync(token), task.palletno, StringComparison.Ordinal)
                        || await writer.ReadReceiptAsync(token) != 0)
                        throw new InvalidOperationException("等待PLC产品信息申请及接收完成");
                    task.destackingstartedat = DateTime.Now;
                    task.flowstep = 91;
                    break;
                case 91:
                    if (await ProductWriter(task.stationno).ReadReceiptAsync(token) != 0)
                        throw new InvalidOperationException("等待PLC接收产品数据");
                    task.status = 3;
                    task.flowstep = 92;
                    break;
                case 92: // 计划、PLC 实际数量、视觉数量一致且 WMS 确认后方可判合格。
                    // 拆垛核对阶段保持“拆垛中”：暂停/恢复后状态会被置回 2（等待RGV），这里纠正。
                    task.status = 3;
                    await CheckDestackAsync(task, token);
                    break;
                case 96: // 上一轮已保存数量和监管码清单，本轮才发送 WMS。
                case 97: // 出盘交接后只完成既有 WMS 回报。
                    await ReportDestackAsync(task, token);
                    break;
                case 93:
                    await PublishInspectionAsync(task, token);
                    break;
                case 94: // PLC 清零收到标志后保存本次检验结果。
                    if (await ReadIntAsync(WriteDb(), InspectionOffset(task.stationno) + 2, token) != 0)
                        throw new InvalidOperationException("等待PLC接收拆垛检验结果");
                    if (task.inspectionresult == 1)
                    {
                        await FinishInspectionAsync(task, "WMS确认，PLC已接收合格结果");
                    }
                    else
                    {
                        task.flowstep = 95;
                        task.status = 6;
                        task.lasterror = "拆垛检验不合格，等待现场处理";
                    }
                    break;
                case 95:
                    // 人工恢复后重新汇总同一个任务的扫码及件数。
                    task.inspectionresult = 0;
                    task.status = 3;
                    task.flowstep = 92;
                    break;
                default:
                    throw new InvalidOperationException("未知拆垛检验步骤 " + task.flowstep);
            }
        }

        private async Task ProcessProductReplyAsync(TaskInfo task, DestackerStationSetting setting, CancellationToken token)
        {
            DestackerProductRequestIo request = ProductRequest(task.stationno);
            switch (task.flowstep)
            {
                case 110:
                    await request.CheckProductRequestAsync(task.palletno, token);
                    StoreProduct(task, await PollPalletAsync(task, token), setting);
                    task.flowstep = 111;
                    break;
                case 111:
                    await request.CheckProductRequestAsync(task.palletno, token);
                    await RequireProductSlotAsync(task, token);
                    await ProductWriter(task.stationno).WritePayloadAsync(task.plcdata!, token);
                    task.flowstep = 112;
                    break;
                case 112:
                    await request.CheckProductRequestAsync(task.palletno, token);
                    await PublishAsync(task, ProductWriter(task.stationno), 113, token);
                    break;
                case 113:
                    if (await ProductWriter(task.stationno).ReadReceiptAsync(token) != 0)
                        throw new InvalidOperationException("等待PLC接收产品申请回复");
                    DestackerProductRequest current = await request.ReadProductRequestAsync(token);
                    if (current.RequestFlag != 1 || current.PalletNo == task.palletno)
                        await request.ClearProductRequestAsync(task.palletno, token);
                    task.flowstep = 100;
                    task.status = 8;
                    break;
                default:
                    throw new InvalidOperationException("未知产品信息回复步骤 " + task.flowstep);
            }
        }

        private async Task RequireProductSlotAsync(TaskInfo task, CancellationToken token)
        {
            // 本侧几个业务共用一份产品区，等写入或提交中的一方交出这份数据。
            bool occupied = await Db.Queryable<TaskInfo>().AnyAsync(x => x.id != task.id && x.stationno == task.stationno
                && x.groupno == GroupNo && x.flowversion == FlowVersion && x.status != 8 && x.status != 9
                && (x.businesstype == 1 && (x.flowstep == 7 || x.flowstep == 8 || x.pendingnextstep == 7)
                    || (x.businesstype == 1 || x.businesstype == PlcTaskBusiness.DestackInspection)
                        && (x.flowstep == 91 || x.flowstep == 112 || x.flowstep == 113 || x.pendingnextstep == 91)
                    || x.businesstype == 1 && x.source == "PLC产品申请"
                        && x.flowstep >= 110 && x.flowstep <= 113));
            DestackerProductWriter writer = ProductWriter(task.stationno);
            short receipt = await writer.ReadReceiptAsync(token);
            if (receipt != 0)
            {
                string slotPallet = await writer.ReadPalletNoAsync(token);
                // 产品区里是上一托数据、且该托在本工位已无未完成任务：属于 PLC 未清的滞留标志，
                // 清 0 后继续，避免新托盘一直卡在“等待本侧PLC产品信息接收完成”。
                bool stale = !string.IsNullOrWhiteSpace(slotPallet)
                    && !string.Equals(slotPallet, task.palletno, StringComparison.Ordinal)
                    && !await Db.Queryable<TaskInfo>().AnyAsync(x => x.palletno == slotPallet
                        && x.stationno == task.stationno && x.groupno == GroupNo
                        && x.status != 8 && x.status != 9);
                if (stale)
                {
                    WritePlcDetail(LogRiskLevel.High, "产品信息",
                        "清除滞留的PLC产品收到标志",
                        "产品区托盘=" + slotPallet + "（本站位已无未完成任务）；收到标志=" + receipt
                            + "→0；当前托盘=" + task.palletno, slotPallet);
                    await writer.ClearReceiptAsync(token);
                    receipt = 0;
                }
            }
            if (occupied || receipt != 0)
                throw new InvalidOperationException("等待本侧PLC产品信息接收完成");
        }

        private async Task FinishInspectionAsync(TaskInfo task, string message)
        {
            List<ScanRecord> scans = await ReadDestackScansAsync(task);
            long[] scanIds = new long[scans.Count];
            for (int i = 0; i < scans.Count; i++) scanIds[i] = scans[i].id;
            if (scanIds.Length != 0)
            {
                if (task.groupno != 1)
                {
                    await Db.Updateable<ScanRecord>().SetColumns(x => x.processstatus == "处理完成")
                        .SetColumns(x => x.processmessage == message)
                        .Where(x => scanIds.Contains(x.id)).ExecuteCommandAsync();
                }
                else if (!task.wmsscanrequired)
                {
                    // 国外模式没有逐箱 WMS 结果，数量上报后统一收尾；视觉不合格记录保留标注。
                    await Db.Updateable<ScanRecord>().SetColumns(x => x.processstatus == "处理完成")
                        .SetColumns(x => x.processmessage == message)
                        .Where(x => scanIds.Contains(x.id) && x.processstatus == "待汇总").ExecuteCommandAsync();
                }
                // 国内模式保留逐箱「发送成功/发送失败/不合格」标记，供现场追溯。
            }
            task.flowstep = 100;
            task.status = 8;
            // 结单后保留数量台账：迟到的漏扫箱仍可按台账补绑并补报 WMS，扫满后不再参与绑定。
        }

        private async Task CheckDestackAsync(TaskInfo task, CancellationToken token)
        {
            DestackerOutRequest request = await BusinessIo(task.stationno, 2).ReadOutAsync(token);
            // 2026-12-15 版点位：托盘抓取箱数（182/204/228/250）为 PLC 实时已拆数量。
            int block = Profile.BlockIndexForStation(task.stationno);
            bool right = DestackerGroupProfile.IsRightSide(task.stationno);
            short plcDestacked = await ReadIntAsync(ReadDb(),
                DestackerGroupProfile.DestackCountOffset(block, right), token);
            bool outRequested = request.RequestOut && request.PalletNo == task.palletno;
            int destackedBoxes = request.DestackedBoxes;
            bool group1 = task.groupno == 1;
            // 一期整拆已在拆垛完成时写过 DB500 确认，空托盘先去了叠盘机，PLC 计数器可能随出盘复位；
            // 已拆数量以确认时的计划数量为准，拆垛检验继续等扫码上报完成计划数后才结单。
            bool earlyConfirmed = group1 && task.wholepallet == 1 && task.completeconfirmed == 1;
            // 优先用 DB600 实时拆垛计数器 plcDestacked（稳定），request.DestackedBoxes（出盘申请携带值）作为兜底。
            // 出盘申请晚于拆垛完成确认出现，未出现时不强制清零，避免 PLC 已拆值丢失。
            int effectiveDestacked;
            if (earlyConfirmed)
                effectiveDestacked = task.destackboxcount;
            else if (plcDestacked > 0 && plcDestacked <= task.boxcount)
                effectiveDestacked = plcDestacked;
            else if (destackedBoxes >= 0 && destackedBoxes <= task.boxcount)
                effectiveDestacked = destackedBoxes;
            else
                effectiveDestacked = 0;
            task.actualdestackcount = effectiveDestacked;

            // 拆垛过程中也按扫码记录实时重算已扫并落台账，申请到达前页面即可看到计划/已拆/已扫进度。
            List<ScanRecord> scans = await ReadDestackScansAsync(task);
            // 判重键与扫码服务保持一致：国内模式以监管码为箱唯一标识（内部箱码可能是物料代码，同托多箱相同），
            // 国外模式按内部箱码判重；主标识缺失时退到另一个码，两个都没有才按记录保留。
            bool keyByTraceCode = task.wmsscanrequired;
            List<ScanRecord> uniqueScans = new List<ScanRecord>();
            HashSet<string> scanKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (ScanRecord scan in scans)
            {
                bool hasBoxCode = scan.internalcode != "0" && scan.internalcode.Length != 0;
                bool hasTraceCode = scan.tracecode != "0" && scan.tracecode.Length != 0;
                string key;
                if (keyByTraceCode)
                    key = hasTraceCode ? "监管码:" + scan.tracecode
                        : hasBoxCode ? "箱码:" + scan.internalcode
                        : "记录:" + scan.id;
                else
                    key = hasBoxCode ? "箱码:" + scan.internalcode
                        : hasTraceCode ? "监管码:" + scan.tracecode
                        : "记录:" + scan.id;
                if (scanKeys.Add(key)) uniqueScans.Add(scan);
            }
            int okScanCount = 0;
            foreach (ScanRecord scan in uniqueScans)
            {
                if (scan.recognitionstatus == "OK") okScanCount++;
            }
            // 一期按每次上报累计出库箱数（含不合格）；国内模式的 WMS 发送失败也计入不合格。
            task.visionscancount = group1 ? uniqueScans.Count : okScanCount;
            // 所有模式都记录计划数量、PLC已拆垛数量和已扫码数量；国内模式仍逐箱上报，国外模式按台账数量汇总上报。
            DestackQuantityRecord quantity = await DestackQuantityStore.SetPlcQuantityAsync(Db, task.palletno,
                task.stationno, task.id, task.actualdestackcount, task.destackboxcount, task.visionscancount, token);
            task.actualdestackcount = quantity.plcdestackedquantity;

            // 四项核对必须等 PLC 本托拆垛完成申请；整拆已确认过时 DB600 申请标志已被 WCS 清掉。
            DestackerCompleteRequest complete = await ReadCompleteRequestAsync(task.stationno, token);
            bool completeRequested = complete.RequestFlag == 1 && complete.PalletNo == task.palletno;
            if (!completeRequested && !earlyConfirmed)
                throw new InvalidOperationException("等待PLC本托拆垛完成申请");
            // 一期整拆新流程：PLC 完成申请一到就先写 DB500 确认放行托盘去叠盘机，不再要求已拆数量等于计划；
            // 数量不一致只做提醒，后续仍按计划箱数与扫码上报核对，拆垛位锁定到扫码结单后才释放另一侧。
            if (group1 && task.wholepallet == 1 && completeRequested)
            {
                if (!earlyConfirmed)
                {
                    if (plcDestacked != task.destackboxcount)
                    {
                        WritePlcDetail(LogRiskLevel.Medium, "整拆完成确认",
                            "托盘 " + task.palletno + " PLC已拆 " + plcDestacked + " 箱与计划 "
                                + task.destackboxcount + " 箱不一致，仍按完成申请先出盘，请核对",
                            "DB600拆垛数量=" + plcDestacked + "；计划拆垛=" + task.destackboxcount
                                + "；原因=整拆以PLC完成申请为准，数量差异只提醒不拦截", task.palletno);
                    }
                    try
                    {
                        await WriteCompleteConfirmAsync(task, token);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException)
                    {
                        // 写 PLC 失败按等待处理，下一轮继续尝试，不把整拆任务转人工暂停。
                        throw new InvalidOperationException("等待写入拆垛完成确认：" + ex.Message);
                    }
                    earlyConfirmed = true;
                    if (plcDestacked != task.destackboxcount)
                    {
                        // 差异已提醒；本托继续按计划箱数核对扫码/WMS，避免 PLC 计数差异把任务直接判成不合格。
                        task.actualdestackcount = task.destackboxcount;
                        await DestackQuantityStore.SetPlcQuantityAsync(Db, task.palletno, task.stationno,
                            task.id, task.actualdestackcount, task.destackboxcount, task.visionscancount, token);
                    }
                }
                else
                {
                    // 上次确认已写但清申请标志失败，补清一次，避免 PLC 一直保持申请。
                    try { await ClearCompleteRequestAsync(task.stationno, token); }
                    catch (Exception ex) { ReportAlarm(task, "整拆完成确认已写，但清申请标志失败：" + ex.Message); }
                }
            }
            // 出盘请求位在 WCS 写 DB500 确认后才出现，届时再校整拆模式。
            // PLC 调试期可能把整拆模式写成 0，与 ProcessOut 一样按同托任务已确认的模式兜底，不因 0 把检验任务暂停。
            if (outRequested && request.WholePallet is 1 or 2 && request.WholePallet != task.wholepallet)
                throw new InvalidOperationException("拆垛完成申请与当前任务的整拆模式不一致");

            bool foreignMode = task.groupno == 1 && !task.wmsscanrequired;

            if (outRequested) RequireDestackRemainder(task, request);

            // 拆垛完成必须核对完才允许出盘：漏扫不再插入占位记录，统一等待视觉扫码补齐计划数量。

            bool hasNg = false;
            foreach (ScanRecord scan in scans)
            {
                // NG 记录已补发成功或已补录时，监管码已通过 WMS 确认，不再作为结单阻塞项。
                if (scan.recognitionstatus == "NG"
                    && scan.processstatus is not ("发送成功" or "补发成功" or "已补录"))
                {
                    hasNg = true;
                    break;
                }
            }
            if (group1 && task.wmsscanrequired && !hasNg)
            {
                foreach (ScanRecord scan in scans)
                {
                    if (scan.processstatus is "发送失败" or "WMS拒绝" or "补录失败")
                    {
                        hasNg = true;
                        break;
                    }
                }
            }
            bool destackedMatches = earlyConfirmed || plcDestacked == task.destackboxcount
                || task.wholepallet == 2 && plcDestacked == task.boxcount
                    && task.zeroremainderstate == EmptyPalletConfirmed;
            // 用户要求：PLC 明确拆垛完成后才进入检验判定。
            // 完成申请可能提前置位或残留，必须以 PLC 已拆数量达到计划（或零拆确认空托）为准；
            // 未完成时只刷新进度并等待，避免托盘刚到位、0 箱时直接判不合格。
            if (!destackedMatches)
                throw new InvalidOperationException("等待PLC拆垛完成（已拆 " + plcDestacked
                    + "/" + task.destackboxcount + "）");
            bool plcCountMatches = task.actualdestackcount == task.destackboxcount;

            // 一期国内模式：扫码必须达到计划数量，同时 WMS 已确认全部监管码，才允许结单。
            bool wmsComplete = false;
            if (group1 && task.wmsscanrequired)
            {
                DestackQuantityRecord? ledger = await DestackQuantityStore.GetAsync(Db, task.palletno);
                int planned = ledger?.planquantity > 0 ? ledger.planquantity : task.destackboxcount;
                wmsComplete = ledger != null && ledger.wmsreportsuccess == 1
                    && (ledger.wmsconfirmedquantity ?? 0) >= planned
                    && (ledger.wmsremainingquantity ?? -1) == 0;
                if (!wmsComplete)
                {
                    // 回执未带累计数量时，以逐箱记录全部“发送成功/补录成功”作为兜底完成条件。
                    int accepted = scans.Count(x => x.processstatus is "发送成功" or "补录成功");
                    bool noPending = !scans.Any(x => x.processstatus is "待WMS确认" or "待重发" or "补录待WMS");
                    if (accepted >= planned && noPending)
                    {
                        wmsComplete = true;
                        await DestackQuantityStore.MarkWmsReportedAsync(Db, task.palletno, token, task.id);
                    }
                }
                if (!wmsComplete)
                {
                    task.lasterror = "等待WMS确认全部监管码（已确认 "
                        + (ledger?.wmsconfirmedquantity ?? 0) + "/" + planned
                        + "，剩余 " + (ledger?.wmsremainingquantity ?? -1) + "）";
                }
            }

            // 国外模式只按数量核对；国内整拆/零拆都必须满足已扫=计划才算数量齐全。
            if (foreignMode)
            {
                if (!plcCountMatches || !destackedMatches)
                {
                    task.inspectionresult = 2;
                    ReportAlarm(task, "计划、拆垛或已拆数量不一致（计划拆垛=" + task.destackboxcount
                        + "，PLC已拆=" + task.actualdestackcount + "，PLC数量区=" + plcDestacked
                        + "，已拆匹配=" + destackedMatches + "）");
                    task.flowstep = 93;
                    return;
                }
            }
            else
            {
                // PLC 发出拆垛完成申请后，视觉仍可能在上报；PLC 数量和已拆数量均正确时，等本托盘的记录到齐。
                if (!hasNg && plcCountMatches && destackedMatches && task.visionscancount < task.destackboxcount)
                    throw new InvalidOperationException("等待本站群当前托盘的视觉扫码达到计划数量（计划"
                        + task.destackboxcount + "，已扫" + task.visionscancount
                        + "，PLC已拆" + task.actualdestackcount + "）");

                bool countsMatch = plcCountMatches && task.visionscancount == task.destackboxcount;
                if (hasNg || !countsMatch || !destackedMatches)
                {
                    task.inspectionresult = 2;
                    ReportAlarm(task, "视觉识别异常或计划、拆垛、扫码、已拆数量不一致（计划拆垛=" + task.destackboxcount
                        + "，PLC已拆=" + task.actualdestackcount + "，视觉扫码=" + task.visionscancount
                        + "，PLC数量区=" + plcDestacked + "，存在NG=" + hasNg
                        + "，已拆匹配=" + destackedMatches + "）");
                    task.flowstep = 93;
                    return;
                }
            }

            if (group1 && task.wmsscanrequired && !wmsComplete)
                throw new InvalidOperationException(task.lasterror);

            // 一期国内模式已在扫码时逐箱按监管码上报，这里不再汇总监管码；其他期保留原汇总上报。
            if (!group1 && task.wmsscanrequired)
            {
                string[] codes = new string[uniqueScans.Count];
                for (int i = 0; i < uniqueScans.Count; i++) codes[i] = uniqueScans[i].tracecode.Trim();
                bool invalidCode = false;
                HashSet<string> distinctCodes = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < codes.Length; i++)
                {
                    if (codes[i].Length == 0 || codes[i] == "0" || codes[i].Length > 128)
                        invalidCode = true;
                    distinctCodes.Add(codes[i]);
                }
                if (invalidCode || distinctCodes.Count != codes.Length)
                {
                    task.inspectionresult = 2;
                    task.flowstep = 93;
                    ReportAlarm(task, "关联物料的监管码缺失或重复");
                    return;
                }
                // 回执超时后沿用同一批码、同一顺序和同一流水。人工恢复也可能进入此步。
                task.wmsreportcodes ??= JsonSerializer.Serialize(codes);
            }
            task.flowstep = 96;
        }

        /// <summary>本站群已下发拆垛的任务。暂停或下发结果待核对时仍保留归属。</summary>
        internal static ISugarQueryable<TaskInfo> ActiveDestacks(ISqlSugarClient db, int groupNo, int stationGroup)
        {
            int leftStation = stationGroup * 100 + 5;
            int rightStation = leftStation + 1;
            return db.Queryable<TaskInfo>().Where(x => x.groupno == groupNo && x.flowversion == FlowVersion
                && (x.businesstype == 1 || x.businesstype == PlcTaskBusiness.DestackInspection)
                && (x.stationno == leftStation || x.stationno == rightStation)
                && (x.flowstep >= 91 && x.flowstep <= 96 || x.flowstep == 9 && x.pendingnextstep == 91)
                && x.status != 8 && x.status != 9);
        }

        /// <summary>
        /// 视觉上报归属任务：本站群当前占用的入盘搬运（5～8）或拆垛检验任务。
        /// 不要求拆垛机已开始工作，入盘阶段收到扫码即可关联，建拆垛检验任务时再迁移记录。
        /// </summary>
        internal static ISugarQueryable<TaskInfo> ScanOwners(ISqlSugarClient db, int groupNo, int stationGroup)
        {
            int leftStation = stationGroup * 100 + 5;
            int rightStation = leftStation + 1;
            return db.Queryable<TaskInfo>().Where(x => x.groupno == groupNo && x.flowversion == FlowVersion
                && (x.stationno == leftStation || x.stationno == rightStation)
                && x.status != 8 && x.status != 9
                && (x.businesstype == 1 && x.flowstep >= 5 && x.flowstep <= 8
                    || (x.businesstype == 1 || x.businesstype == PlcTaskBusiness.DestackInspection)
                        && (x.flowstep == 9 || x.flowstep == 91 || x.flowstep == 92 || x.flowstep == 96
                            || x.flowstep == 97)));
        }

        private async Task<List<ScanRecord>> ReadDestackScansAsync(TaskInfo task)
        {
            int stationGroup = task.stationno / 100;
            // 先按本次任务和本站群取记录，再复核托盘。历史记录只有任务和站群归属。
            List<ScanRecord> scans = await Db.Queryable<ScanRecord>()
                .Where(x => x.taskid == task.id && x.stationgroup == stationGroup)
                .OrderBy(x => x.id).ToListAsync();
            List<ScanRecord> result = new List<ScanRecord>();
            foreach (ScanRecord scan in scans)
            {
                if (scan.palletno == null
                    || string.Equals(scan.palletno, task.palletno, StringComparison.Ordinal))
                    result.Add(scan);
            }
            return result;
        }

        /// <summary>在原托盘任务下补录一条 NG，沿用该任务的检验和 WMS 实绩流程。</summary>
        public async Task CorrectDestackScanAsync(ScanRecord correction, CancellationToken token)
        {
            await TaskGate.WaitAsync(token);
            try
            {
                // 和本组轮询共用锁，防止在汇总箱数或生成 WMS 实绩时更改扫码内容。
                ScanRecord? scan = await Db.Queryable<ScanRecord>().FirstAsync(x => x.id == correction.id);
                if (scan?.taskid == null || scan.stationgroup != correction.stationgroup || scan.recognitionstatus != "NG")
                    throw new InvalidOperationException("请选择已关联一期拆垛任务的 NG 记录");
                TaskInfo? owner = await ActiveDestacks(Db, GroupNo, scan.stationgroup!.Value).FirstAsync(x => x.id == scan.taskid);
                if (owner == null || scan.palletno != null && scan.palletno != owner.palletno ||
                    owner.status == 10 || owner.flowstep is not (91 or 92 or 95) || owner.wmsreportcodes != null)
                    throw new InvalidOperationException("请在原任务等待扫码或检验异常待恢复时补录");
                string[] values = new[]
                {
                    correction.productiondate, correction.expirydate, correction.productbatchno,
                    correction.tracecode, correction.internalcode
                };
                bool hasZeroValue = false;
                foreach (string value in values)
                {
                    if (value == "0")
                    {
                        hasZeroValue = true;
                        break;
                    }
                }
                if (correction.recognitionstatus != "OK" || hasZeroValue)
                    throw new InvalidOperationException("请先核对实物并补齐扫码信息");
                if (correction.productiondate.Length > 10 || correction.expirydate.Length > 10 ||
                    correction.productbatchno.Length > 32 || correction.tracecode.Length > 64 || correction.internalcode.Length > 64)
                    throw new InvalidOperationException("补录字段超出允许长度");

                correction.processstatus = "已补录";
                correction.processmessage = owner.status == 6
                    ? "已保存，请在任务调度恢复原托盘任务"
                    : "已保存，等待原托盘任务核验并上报WMS";
                await Db.Updateable(correction).UpdateColumns(x => new
                {
                    x.recognitionstatus,
                    x.productiondate,
                    x.expirydate,
                    x.productbatchno,
                    x.tracecode,
                    x.internalcode,
                    x.processstatus,
                    x.processmessage
                }).ExecuteCommandAsync();
            }
            finally { TaskGate.Release(); }
        }

        private async Task ReportDestackAsync(TaskInfo task, CancellationToken token)
        {
            if (task.groupno == 1 && task.wmsscanrequired)
            {
                // 一期国内模式：每箱扫码时已按监管码上报 WMS，拆垛完成只做汇总判定。
                task.inspectionresult = 1;
                task.flowstep = 93;
                return;
            }

            // 国外模式不逐箱上报：以数据库台账为准，计划、已拆垛、已扫码三个数量一致后才上报 WMS。
            if (!task.wmsscanrequired)
            {
                DestackQuantityRecord? quantity = await DestackQuantityStore.GetAsync(Db, task.palletno);
                if (quantity == null)
                {
                    await DestackQuantityStore.SetPlcQuantityAsync(Db, task.palletno, task.stationno, task.id,
                        task.actualdestackcount, task.destackboxcount, task.visionscancount, token);
                    quantity = await DestackQuantityStore.GetAsync(Db, task.palletno);
                }

                int planned = quantity?.planquantity ?? task.destackboxcount;
                int destacked = quantity?.plcdestackedquantity ?? 0;
                int scanned = quantity?.scannedquantity ?? task.visionscancount;
                if (planned <= 0 || destacked != planned || scanned != planned)
                    throw new InvalidOperationException("等待计划、已拆垛、已扫码数量一致（计划 "
                        + planned + "，已拆 " + destacked + "，已扫 " + scanned + "）");
                // 台账是上报数量的唯一依据，回填任务字段便于前端查看。
                task.actualdestackcount = destacked;
                task.visionscancount = scanned;
            }

            if (!_destackReports.TryGetValue(task.id, out var pending) || pending.Session.IsCancellationRequested)
            {
                pending = (Wms.ConfirmDestackAsync(task, token), token);
                _destackReports[task.id] = pending;
                _ = pending.Receipt.ContinueWith(faulted => _ = faulted.Exception,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            if (!pending.Receipt.IsCompleted)
                throw new InvalidOperationException("等待 WMS 确认拆垛数据");

            _destackReports.Remove(task.id);
            bool? confirmed;
            try { confirmed = await pending.Receipt; }
            catch (WmsReportRejectedException ex)
            {
                ReportAlarm(task, ex.Message);
                confirmed = false;
            }
            if (confirmed == null) throw new InvalidOperationException("等待 WMS 确认拆垛数据");
            // 上报 WMS 成功后在台账标记 wmsreportsuccess=1 并保留记录；失败保留未上报状态，恢复后可重报。
            if (!task.wmsscanrequired && confirmed.Value)
                await DestackQuantityStore.MarkWmsReportedAsync(Db, task.palletno, token, task.id);
            task.inspectionresult = confirmed.Value ? (short)1 : (short)2;
            if (task.flowstep == 97)
            {
                if (confirmed.Value)
                {
                    await FinishInspectionAsync(task, "WMS 已确认出盘后的拆垛实绩");
                }
                else
                {
                    task.status = 9;
                    task.flowstep = 100;
                }
                return;
            }
            task.flowstep = 93;
        }

        private async Task PublishInspectionAsync(TaskInfo task, CancellationToken token)
        {
            if (task.groupno == 1)
            {
                // 一期逐箱结果已在扫码时回写 PLC 扫码区，这里只按汇总核对结果收尾，不再重复写 PLC。
                if (task.inspectionresult == 1)
                {
                    await FinishInspectionAsync(task, "扫码核验完成");
                }
                else
                {
                    task.status = 6;
                    task.flowstep = 95;
                    task.lasterror = "拆垛扫码检验不合格，等待现场处理（计划拆垛=" + task.destackboxcount
                        + "，PLC已拆=" + task.actualdestackcount + "，视觉扫码=" + task.visionscancount
                        + "，托盘余箱=" + task.zeroremainderstate + "）";
                    ReportAlarm(task, task.lasterror);
                }
                return;
            }

            DestackerOutRequest request = await BusinessIo(task.stationno, 2).ReadOutAsync(token);
            // 出盘请求位在 WCS 写 DB500 确认后才出现；未出现时按拆垛完成申请核对，出现时再校托盘一致。
            if (request.RequestOut && request.PalletNo != task.palletno)
            {
                task.status = 9;
                task.lasterror = "PLC 出盘申请已变更，拆垛检验结果待人工核对";
                ReportAlarm(task, task.lasterror);
                return;
            }
            if (task.wholepallet == 2)
            {
                // 发布前复核本侧已拆数量，覆盖已排队的检验结果。
                RequireDestackRemainder(task, request);
            }

            int stationGroup = task.stationno / 100;
            // 同条线的左右位共享扫码反馈区。前一结果确认后，另一侧才可以发布。
            bool previousPending = await Db.Queryable<TaskInfo>().AnyAsync(x => x.id != task.id
                && x.stationno >= stationGroup * 100 + 5 && x.stationno <= stationGroup * 100 + 6
                && x.flowversion == FlowVersion && (x.businesstype == 1 || x.businesstype == PlcTaskBusiness.DestackInspection)
                && (x.flowstep == 94 || x.status == 10 && x.pendingnextstep == 94)
                && x.status != 8 && x.status != 9);
            if (previousPending) throw new InvalidOperationException("等待同线上一条拆垛结果确认");
            int offset = InspectionOffset(task.stationno);
            int db = WriteDb();
            if (await ReadIntAsync(db, offset + 2, token) != 0)
                throw new InvalidOperationException("等待PLC扫码收到标志清零");
            await WriteIntAsync(db, offset, task.inspectionresult, token);
            await MarkSendingAsync(task, 94);
            await WriteIntAsync(db, offset + 2, 1, token);
            task.pendingnextstep = 0;
            task.flowstep = 94;
            task.status = 3;
        }

        private static void RequireDestackRemainder(TaskInfo task, DestackerOutRequest request)
        {
            if (task.wholepallet == 2 && task.zeroremainderstate != EmptyPalletConfirmed
                && request.RequestOut && request.PalletNo == task.palletno
                && request.WholePallet == 2 && request.DestackedBoxes == task.boxcount)
            {
                // 零拆却已整托拆完，在 WCS 报警暂停。恢复后重新做检验，避免发布已排队的旧结果。
                task.inspectionresult = 0;
                task.flowstep = 92;
                RequirePartialRemainder(task, 0);
            }
        }

        /// <summary>
        /// 流程二/三：拆垛完成出盘。
        /// 整拆（余箱必为 0）送叠盘机，此过程不二次核对托盘码；
        /// 零拆一律送拣选口回库，即使 PLC 上报余箱为 0 也不送叠盘机。
        /// </summary>
        private async Task ProcessOutAsync(TaskInfo task, CancellationToken token)
        {
            PlcBusinessIo io = BusinessIo(task.stationno, 2);
            switch (task.flowstep)
            {
                case 1: // 按本站出盘申请确定路由及余箱数量。
                    DestackerOutRequest request = await io.ReadOutAsync(token);
                    if (!request.RequestOut || request.PalletNo != task.palletno)
                        throw new InvalidOperationException("等待与本次托盘一致的出盘申请");
                    TrackOutDestacked(task, request);
                    int fullBoxCount = await ResolveFullPalletBoxCountAsync(task, token);
                    int remainingBoxes = fullBoxCount - request.DestackedBoxes;
                    // 不再依赖父入盘任务链：parenttaskid 只保留追溯用途，放行和重发只看 PLC 当前申请。
                    // PLC 整拆模式写 0（未填/调试期语义变动）时，用同托任务上已确认的模式兜底，避免整托回库卡死。
                    int wholePallet = request.WholePallet is 1 or 2
                        ? request.WholePallet : await ResolveKnownWholePalletAsync(task);
                    if (wholePallet is not (1 or 2))
                        throw new InvalidOperationException("PLC 出盘拆垛方式缺失（托盘 " + task.palletno
                            + "：PLC整拆模式=" + request.WholePallet + "，同托任务也查不到整拆模式），请核对现场后重试");
                    if (request.WholePallet is not (1 or 2))
                        WritePlcDetail(LogRiskLevel.Medium, "出盘申请",
                            "托盘 " + task.palletno + " PLC整拆模式=" + request.WholePallet
                            + "，已按同托任务记录的整拆模式=" + wholePallet + "（" + (wholePallet == 1 ? "整拆" : "零拆") + "）继续",
                            "PLC已拆=" + request.DestackedBoxes + "；整托箱数=" + fullBoxCount
                            + "；剩余=" + remainingBoxes, task.palletno);
                    task.wholepallet = wholePallet;
                    if (request.DestackedBoxes < 0 || request.DestackedBoxes > fullBoxCount)
                        throw new InvalidOperationException("PLC 出盘拆垛方式或已拆数量异常（托盘 " + task.palletno
                            + "：整拆模式=" + task.wholepallet + "，PLC已拆=" + request.DestackedBoxes
                            + "，整托箱数=" + fullBoxCount + "，剩余=" + remainingBoxes
                            + "）；核对现场后可在任务上点“按实际箱数放行”填写实际箱数");
                    // 现场要求：整拆以 PLC 完成申请为准先出盘，已拆数量与整托箱数不一致只提醒，不暂停任务。
                    if (task.wholepallet == 1 && remainingBoxes != 0)
                    {
                        WritePlcDetail(LogRiskLevel.Medium, "出盘申请",
                            "托盘 " + task.palletno + " 整拆已拆 " + request.DestackedBoxes
                                + " 箱与整托 " + fullBoxCount + " 箱不一致，仍按完成申请继续出盘，请核对",
                            "PLC已拆=" + request.DestackedBoxes + "；整托箱数=" + fullBoxCount
                                + "；换算剩余=" + remainingBoxes + "；原因=整拆数量差异只提醒不拦截", task.palletno);
                    }
                    // 零拆且已整托拆完时，如果父任务/检验任务已不存在，直接采纳 PLC 申请作为空托确认，
                    // 避免前置任务链缺失导致出盘任务无法继续或重发。
                    if (task.wholepallet == 2 && remainingBoxes == 0 && task.zeroremainderstate == 0)
                        task.zeroremainderstate = EmptyPalletConfirmed;
                    RequirePartialRemainder(task, remainingBoxes);
                    task.boxcount = remainingBoxes;
                    task.pallettype = (int)TaskGroupHelper.GetPalletType(task.palletno);
                    // 零拆一律回拣选口；只有整拆空托盘才送叠盘机。
                    if (task.wholepallet == 1)
                        await SelectOutStackerAsync(task);
                    else task.targetstation = TaskGroupHelper.GetPickStationByStation(task.stationno);
                    task.flowstep = 3;
                    task.status = 2;
                    break;
                case 3:
                    request = await io.ReadOutAsync(token);
                    // PLC 整拆模式写 0 时按同托任务已知模式比对，避免调试期语义变动导致回库中断。
                    int currentWhole = request.WholePallet is 1 or 2
                        ? request.WholePallet : await ResolveKnownWholePalletAsync(task);
                    if (!request.RequestOut || request.PalletNo != task.palletno
                        || currentWhole != task.wholepallet)
                        throw new InvalidOperationException("拆垛出盘申请已变化：PLC托盘=" + request.PalletNo
                            + "，任务托盘=" + task.palletno + "；PLC整拆模式=" + request.WholePallet
                            + "，任务整拆模式=" + task.wholepallet + "；PLC申请请求位=" + request.RequestOut);
                    TrackOutDestacked(task, request);
                    // PLC 上报申请标志1，WCS 收到任务即改0；后续以请求位和托盘号跟踪本次申请。
                    if (request.RequestFlag == 1) await io.ClearOutAsync(task.palletno, token);
                    int fullCount = await ResolveFullPalletBoxCountAsync(task, token);
                    int remaining = fullCount - request.DestackedBoxes;
                    if (task.wholepallet == 2 && remaining <= 0
                        && (remaining < 0 || task.zeroremainderstate != EmptyPalletConfirmed))
                    {
                        task.flowstep = 1; // 人工核对后，从出盘申请重新取数。
                        RequirePartialRemainder(task, remaining);
                    }
                    if (remaining != task.boxcount)
                    {
                        if (remaining < 0 || remaining > fullCount)
                            throw new InvalidOperationException("拆垛出盘已拆数量异常：任务记录剩余=" + task.boxcount
                                + "，PLC已拆=" + request.DestackedBoxes + "，整托箱数=" + fullCount
                                + "（托盘 " + task.palletno + "）");
                        if (task.wholepallet == 1)
                        {
                            // 整拆数量差异只提醒，按 PLC 最新值继续出盘，不暂停任务。
                            WritePlcDetail(LogRiskLevel.Medium, "出盘申请",
                                "托盘 " + task.palletno + " 整拆已拆数量变化：任务剩余 " + task.boxcount
                                    + " → PLC换算剩余 " + remaining + "，仍继续出盘",
                                "PLC已拆=" + request.DestackedBoxes + "；整托箱数=" + fullCount
                                    + "；原因=整拆数量差异只提醒不拦截", task.palletno);
                        }
                        // 零拆过程中 PLC 已拆数量会随拆垛进度变化，以最新 PLC 值换算的剩余数量为准继续出盘。
                        task.boxcount = remaining;
                    }
                    // 零拆托盘必须等计划箱数全部收到扫码记录并成功上报WMS后，才能让RGV接货离开拆垛位。
                    if (task.wholepallet == 2)
                    {
                        string? scanPending = await PendingDestackScanReportAsync(task);
                        if (scanPending != null)
                            throw new InvalidOperationException(scanPending);
                        await RefreshDestackInspectionCountsAsync(task);
                    }
                    // 接货前复核已排队任务的整拆叠盘机目的地；零拆固定回拣选口。
                    if (task.wholepallet == 1) await SelectOutStackerAsync(task);
                    if (!await OutTargetReadyAsync(task, token) || !await CanUseRgvAsync(task)) return;
                    await SendRgvAsync(task, task.targetstation, false, 4, token);
                    break;
                case 4:
                    if (task.wholepallet == 1)
                    {
                        RgvSnapshot rgv = await Rgv.RefreshAsync(task.rgvno, token);
                        if (!rgv.IsFresh || rgv.Status?.TaskNo != task.id || rgv.Status.GoodsState != 2
                            || rgv.Feedback?.DeliverRequest != 1)
                        {
                            // 车辆回显任务号异常（网络/车辆程序导致）时，用 DB22 托盘码兜底认定本任务，
                            // 车上有货且托盘号一致就继续送货，避免整条线卡在握手。
                            if (!PickupConfirmedByPallet(rgv, task))
                                throw new InvalidOperationException("等待整拆任务接货及RGV申请送货");
                            WritePlcDetail(LogRiskLevel.Medium, "RGV任务号异常",
                                "托盘 " + task.palletno + " 车辆 " + task.rgvno + " 回显任务号 "
                                + (rgv.Status?.TaskNo.ToString() ?? "未知") + " 与任务 " + task.id
                                + " 不一致，已按 DB22 托盘码认定本任务继续送货",
                                "DB22托盘码=" + (rgv.Feedback?.PalletNo ?? "") + "；载货=" + (rgv.Status?.GoodsState ?? -1)
                                + "；送货申请=" + (rgv.Feedback?.DeliverRequest ?? -1), task.palletno);
                        }
                        task.flowstep = 6;
                        await ClearRgvCommandAsync(task, false, token);
                    }
                    else await VerifyPickupAsync(task, token);
                    break;
                case 6:
                    RequirePartialRemainder(task, task.boxcount);
                    if (task.wholepallet == 1) await SelectOutStackerAsync(task);
                    if (!await OutTargetReadyAsync(task, token)) return;
                    await SendRgvAsync(task, task.targetstation, true, 7, token);
                    break;
                case 7:
                    if (!await Traffic.IsDeliveredAsync(task, token))
                        throw new InvalidOperationException("等待拆垛出盘交接完成");
                    await ClearRgvCommandAsync(task, true, token);
                    task.vehicleassigned = false;
                    if (task.wholepallet == 2) task.inboundtime ??= DateTime.Now;
                    task.flowstep = 8;
                    break;
                case 8:
                    RequirePartialRemainder(task, task.boxcount);
                    request = await io.ReadOutAsync(token);
                    if (request.RequestFlag != 1 || request.PalletNo == task.palletno)
                        await io.ClearOutAsync(task.palletno, token);
                    task.flowstep = task.boxcount == 0 ? 100 : 9;
                    if (task.flowstep == 100) task.status = 8;
                    _lastOutRemainders.Remove(task.id);
                    break;
                default:
                    throw new InvalidOperationException("未知出盘步骤 " + task.flowstep);
            }
        }

        /// <summary>
        /// 车辆回显任务号异常时的兜底：DB22 托盘码与本任务一致、且已载货并申请送货，视为接货完成。
        /// 车辆任务号只用于核对，实物托盘号才是本任务的唯一依据。
        /// </summary>
        private static bool PickupConfirmedByPallet(RgvSnapshot rgv, TaskInfo task)
        {
            return rgv.IsFresh && rgv.Connected
                && rgv.Status is { GoodsState: 2 }
                && rgv.Feedback is { DeliverRequest: 1 } feedback
                && !string.IsNullOrWhiteSpace(feedback.PalletNo)
                && string.Equals(feedback.PalletNo.Trim(), task.palletno.Trim(), StringComparison.Ordinal);
        }

        /// <summary>记录 PLC 出盘已拆数量变化：首次读取留初始值，之后每次变化记录前后值和关键字段。</summary>
        private void TrackOutDestacked(TaskInfo task, DestackerOutRequest request)
        {
            if (!request.RequestOut || request.PalletNo != task.palletno) return;
            string detail = $"任务箱数={task.boxcount}；PLC已拆数量={request.DestackedBoxes}；"
                + $"托盘号='{request.PalletNo}'（ASCII）；整拆模式={request.WholePallet}（1整拆/2零拆）；申请标志={request.RequestFlag}";
            if (!_lastOutRemainders.TryGetValue(task.id, out int last))
            {
                _lastOutRemainders[task.id] = request.DestackedBoxes;
                WritePlcDetail(LogRiskLevel.Low, "出盘申请",
                    $"托盘 {task.palletno} PLC已拆数量初始值={request.DestackedBoxes}", detail, task.palletno);
                return;
            }
            if (last == request.DestackedBoxes) return;
            _lastOutRemainders[task.id] = request.DestackedBoxes;
            WritePlcDetail(LogRiskLevel.Medium, "出盘申请",
                $"托盘 {task.palletno} PLC已拆数量变化：{last} → {request.DestackedBoxes}",
                $"任务箱数={task.boxcount}；PLC已拆数量 {last} → {request.DestackedBoxes}；"
                + $"托盘号='{request.PalletNo}'（ASCII）；整拆模式={request.WholePallet}（1整拆/2零拆）；申请标志={request.RequestFlag}",
                task.palletno);
        }

        /// <summary>
        /// 取当前托盘整托箱数：出盘任务优先查同托盘最近入盘/检验任务，最后读 DB500 产品区。
        /// 用于把 PLC 已拆数量换算成剩余箱数（出盘/回库路由仍按剩余箱数判断）。
        /// </summary>
        /// <summary>
        /// PLC 出盘申请未给出整拆模式（写 0）时，取同托盘已建任务上确认过的模式兜底：
        /// 入盘/产品申请任务按 WMS 拣选方式写入过整拆模式，可作为调试期 PLC 点位变动的容错。
        /// </summary>
        private async Task<int> ResolveKnownWholePalletAsync(TaskInfo task)
        {
            if (task.wholepallet is 1 or 2) return task.wholepallet;
            TaskInfo? source = await Db.Queryable<TaskInfo>()
                .Where(x => x.groupno == GroupNo && x.palletno == task.palletno
                    && (x.wholepallet == 1 || x.wholepallet == 2))
                .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
            return source?.wholepallet ?? 0;
        }

        private async Task<int> ResolveFullPalletBoxCountAsync(TaskInfo task, CancellationToken token)
        {
            if (task.businesstype != 2 && task.boxcount > 0) return task.boxcount;
            TaskInfo? source = await Db.Queryable<TaskInfo>()
                .Where(x => x.groupno == GroupNo && x.palletno == task.palletno && x.boxcount > 0
                    && (x.businesstype == 1 || x.businesstype == PlcTaskBusiness.DestackInspection))
                .OrderBy(x => x.id, OrderByType.Desc).FirstAsync();
            if (source is { boxcount: > 0 }) return source.boxcount;

            DestackerProductWriter writer = ProductWriter(task.stationno);
            if (string.Equals(await writer.ReadPalletNoAsync(token), task.palletno, StringComparison.Ordinal))
            {
                short count = await writer.ReadBoxCountAsync(token);
                if (count > 0) return count;
            }
            throw new InvalidOperationException("等待整托箱数后核对 PLC 已拆数量（托盘 " + task.palletno + "）");
        }

        private async Task SelectOutStackerAsync(TaskInfo task)
        {
            int palletType = (int)TaskGroupHelper.GetPalletType(task.palletno);
            task.pallettype = palletType;
            List<StackerStationSetting> stackers = await Db.Queryable<StackerStationSetting>()
                .Where(x => x.PlcCode == PlcCode && x.Enabled && x.PalletType == palletType).ToListAsync();
            if (stackers.Count != 1)
                throw new InvalidOperationException("等待整拆配置唯一对应的川字或田字叠盘机");
            task.targetstation = stackers[0].StationNo;
        }

        /// <summary>
        /// 流程四：叠盘机空托盘组回库。
        /// 步骤 3 接货并核验底部托盘码，步骤 6 送货，步骤 8 清 PLC 申请，
        /// 步骤 9 等 WMS 入库回执，步骤 10 等拣选口恢复空闲后结单。
        /// </summary>
        protected override async Task TickStackAsync(PlcBusinessIo io, CancellationToken token)
        {
            if (await FlushPendingAsync(io.StationNo) || !PlcReady()) return;
            StackerStationSetting? setting = await Db.Queryable<StackerStationSetting>()
                .FirstAsync(x => x.StationNo == io.StationNo && x.PlcCode == PlcCode);
            if (setting == null || !setting.Enabled) return;
            await TickNotificationAsync(io.StationNo, token);
            TaskInfo? task = await Db.Queryable<TaskInfo>().Where(x => x.stationno == io.StationNo && x.groupno == GroupNo
                && x.status != 8 && x.status != 9 && x.flowstep != 9).OrderBy(x => x.id).FirstAsync();
            StackerState? state = null;
            if (task is { flowstep: 3, vehicleassigned: false } && task.status != 10)
            {
                state = await io.ReadStackAsync(token);
                if (!state.RequestOut || !StackBottomMatches(state, task))
                {
                    task.status = 9;
                    task.flowstep = 102;
                    task.lasterror = "PLC 已撤回或替换空盘组申请";
                    await SaveAsync(task);
                    task = null;
                }
            }
            if (task != null)
            {
                RequireCurrentVersion(task);
                if (task.pickupfault != 0)
                {
                    await ProcessPickupFaultAsync(task, token);
                    return;
                }
                if (task.status is 6 or 10) return;
                await AdvanceTaskAsync(task, async () =>
                {
                    if (await HandleRgvResendAsync(task, task.businesstype == 1 ? task.flowstep == 5 : task.flowstep == 4, task.flowstep is 7 or 52, token)) return;
                    if (task.flowstep is 51 or 52) await ProcessMismatchAsync(task, token);
                    else await ProcessStackAsync(task, io, token);
                }, token);
                return;
            }

            state ??= await io.ReadStackAsync(token);
            // 最底层托盘槽号等于托盘数量：7 个托盘取第 7 槽，15 个取第 15 槽。
            int stackCount = state.PalletCount;
            string? bottom = stackCount is >= 1 and <= 15 ? state.PalletNos[stackCount - 1] : null;
            bool hasRequest = state.RequestOut && state.RequestFlag == 1;
            if (!await CanAcceptRequestAsync(io.StationNo, 3, state.RequestFlag == 1 ? bottom : null)
                || !hasRequest) return;
            if (string.IsNullOrWhiteSpace(bottom))
                throw new InvalidOperationException("空托盘数量或最底层托盘号不符合PLC申请");

            TaskInfo pickup = NewTask(io.StationNo, 3, "PLC空盘组入库", bottom);
            pickup.pickupstation = io.StationNo;
            pickup.palletcount = state.PalletCount;
            pickup.flowstep = 3;
            // 目标拣选口取 DB600 的 6101(222.0)/6201(268.0) 空闲位，任一空闲即可用对应站群的车入库。
            int pick = await SelectStackTargetAsync(io.StationNo, token);
            if (pick <= 0) return;
            int pickBlock = Profile.BlockIndexForStation(pick);
            pickup.rgvno = Profile.RgvCodes[pickBlock];
            pickup.targetstation = pick;
            if (!await CanUseRgvAsync(pickup) || !(await Rgv.RefreshAsync(pickup.rgvno, token)).CanReceive) return;
            int safeStation = await StackExceptionStationAsync(pickup);
            if (safeStation <= 0) return;
            pickup.exceptionstation = safeStation;

            Db.Ado.BeginTran();
            try
            {
                long taskId = await Db.Insertable(pickup).ExecuteReturnBigIdentityAsync();
                List<TaskPalletRecord> records = new List<TaskPalletRecord>();
                for (int index = 0; index < state.PalletNos.Length; index++)
                {
                    records.Add(new TaskPalletRecord
                    {
                        TaskId = taskId,
                        Slot = index + 1,
                        PalletNo = state.PalletNos[index],
                        RequestedAt = pickup.createtime
                    });
                }
                await Db.Insertable(records).ExecuteCommandAsync();
                Db.Ado.CommitTran();
            }
            catch
            {
                Db.Ado.RollbackTran();
                throw;
            }
            WritePlcTrigger("PLC 空盘组申请触发入库", io.StationNo, pickup.palletno);
        }

        /// <summary>
        /// 空盘组入库目标拣选口：每台 PLC 的第一组叠盘机优先本站群拣选口（xx01），
        /// 第二组叠盘机优先同 PLC 第二站群拣选口；对应口不空闲时改用另一口。
        /// 以 DB600 的空闲位和拣选口托盘号为准。
        /// </summary>
        private async Task<int> SelectStackTargetAsync(int station, CancellationToken token)
        {
            // 目标口必须落在这台 PLC 自己的站群里：6307/6308 对应 6301/6401，不能写死 6101/6201。
            int first = Profile.StationBases[0] * 100 + 1;
            int second = Profile.StationBases.Length > 1 ? Profile.StationBases[1] * 100 + 1 : first;
            int preferred = station % 10 == 8 ? second : first;
            int fallback = preferred == first ? second : first;
            if (await PickReadyAsync(preferred, token)) return preferred;
            if (fallback != preferred && await PickReadyAsync(fallback, token)) return fallback;
            return 0;
        }

        private async Task ProcessStackAsync(TaskInfo task, PlcBusinessIo io, CancellationToken token)
        {
            switch (task.flowstep)
            {
                case 3:
                    // 接货前核对托盘数量和最底层托盘，保护下一次空盘组申请。
                    StackerState state = await io.ReadStackAsync(token);
                    if (!state.RequestOut || !StackBottomMatches(state, task))
                        throw new InvalidOperationException("空盘组申请或最底层托盘已变化");
                    // PLC 上报申请标志1，WCS 收到任务即改0；后续以请求位和托盘清单跟踪本次申请。
                    if (state.RequestFlag == 1) await io.ClearStackAsync(task.palletno, token);
                    if (!await PickReadyAsync(task.targetstation, token))
                        throw new InvalidOperationException("等待拣选口" + task.targetstation + "空闲");
                    if (!await CanUseRgvAsync(task)) return;
                    await SendRgvAsync(task, task.targetstation, false, 4, token);
                    break;
                case 4:
                    // 接货扫码核验通过后先进入 step5，上报 WMS 空盘组入库，再送货。
                    await VerifyPickupAsync(task, token, 5);
                    break;
                case 5:
                    // RGV 接货扫码已核验，按底盘槽（第托盘数量槽）和数量上报 WMS 空盘组入库。
                    await Wms.NotifyStackInboundAsync(task, await StackPalletsAsync(task), token);
                    task.flowstep = 6;
                    break;
                case 6:
                    // 送货前仍以目标拣选口的空闲位和托盘号为空为放行条件。
                    if (!await PickReadyAsync(task.targetstation, token))
                        throw new InvalidOperationException("等待拣选口" + task.targetstation + "空闲");
                    await SendRgvAsync(task, task.targetstation, true, 7, token);
                    break;
                case 7:
                    if (!await Traffic.IsDeliveredAsync(task, token))
                        throw new InvalidOperationException("等待空盘组实际交接完成");
                    await ClearRgvCommandAsync(task, true, token);
                    task.vehicleassigned = false;
                    task.inboundtime ??= DateTime.Now;
                    task.flowstep = 8;
                    break;
                case 8:
                    state = await io.ReadStackAsync(token);
                    if (state.RequestFlag != 0 && !StackBottomMatches(state, task))
                        throw new InvalidOperationException("空盘组申请已变化");
                    await io.ClearStackAsync(task.palletno, token);
                    task.flowstep = 9;
                    break;
                case 10: // WMS 已确认入库请求；现场取走空盘垛不由WCS判定，避免依赖未接通的空闲位。
                    task.flowstep = 100;
                    task.status = 8;
                    break;
                default:
                    throw new InvalidOperationException("未知空盘组回库步骤 " + task.flowstep);
            }
        }

        /// <summary>PLC 按托盘数量存放最底层托盘：7 个在第 7 槽，15 个在第 15 槽。</summary>
        private static bool StackBottomMatches(StackerState state, TaskInfo task)
        {
            int count = state.PalletCount;
            return count == task.palletcount && count is >= 1 and <= 15
                && state.PalletNos[count - 1] == task.palletno;
        }

        private static TaskInfo? FindTransferTask(List<TaskInfo> active)
        {
            foreach (TaskInfo task in active)
            {
                if (task.businesstype is 1 or 2 && (task.vehicleassigned || task.pickupfault != 0
                    || task.flowstep is 5 or 6 or 7 or 51 or 52
                    || task.status == 10 && task.flowstep is 3 or 4))
                    return task;
            }
            return null;
        }

        private static TaskInfo? FindAcknowledgementTask(List<TaskInfo> active)
        {
            foreach (TaskInfo task in active)
            {
                if (task.flowstep == 8) return task;
            }
            return null;
        }

        private static TaskInfo? FindOutboundTask(List<TaskInfo> active, string palletNo)
        {
            foreach (TaskInfo task in active)
            {
                if (task.businesstype == 2 && task.status != 9 && task.palletno == palletNo) return task;
            }
            return null;
        }

        private static bool HasEmptyConfirmed(List<TaskInfo> inspections, string palletNo)
        {
            foreach (TaskInfo inspection in inspections)
            {
                if (inspection.palletno == palletNo && inspection.zeroremainderstate == EmptyPalletConfirmed)
                    return true;
            }
            return false;
        }

        private static TaskInfo? FindProductReplyTask(List<TaskInfo> active)
        {
            foreach (TaskInfo task in active)
            {
                if (task.source == "PLC产品申请" && task.status != 9) return task;
            }
            return null;
        }

        private static bool HasNonAscii(string value)
        {
            foreach (char c in value)
            {
                if (c > 127) return true;
            }
            return false;
        }

        /// <summary>DB22 和 TCP 两路结果都要与任务托盘号一致，整拆出盘绕过这一步。</summary>
        private async Task VerifyPickupAsync(TaskInfo task, CancellationToken token, int nextStep = 6)
        {
            if (task.pickupcorrectedcode is { } corrected)
            {
                string current = await Rgv.ReadPalletNoAsync(task.rgvno, checked((int)task.id), token, task.palletno);
                if (current == corrected && current == task.palletno)
                {
                    task.pickuprgvcode = current;
                    task.flowstep = nextStep;
                    await ClearRgvCommandAsync(task, false, token);
                    WritePickupScanLog(task, current, task.pickuptcpcode, "接货扫码核验一致（人工更正后）", true);
                    return;
                }
                WritePickupScanLog(task, current, task.pickuptcpcode, "接货扫码核验不一致（人工更正后）", false);
                RaisePickupFault(task, 1, current, task.pickuptcpcode, "现场更正后仍与 RGV 或任务托盘号不一致");
                return;
            }

            if (!_pickupScans.TryGetValue(task.id, out var pending) || pending.Session.IsCancellationRequested)
            {
                pending = (Rgv.ReadPickupCodesAsync(task.rgvno, checked((int)task.id), token, task.palletno), token);
                _pickupScans[task.id] = pending;
                // 停机或暂停时轮询可能不会再消费结果。观察后台任务的异常，下一轮仍可读取原结果。
                _ = pending.Scan.ContinueWith(faulted => { _ = faulted.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            if (!pending.Scan.IsCompleted)
                throw new InvalidOperationException("等待本车TCP扫码返回");
            _pickupScans.Remove(task.id);
            RgvPickupCodes scanned;
            try { scanned = await pending.Scan; }
            catch (RgvPickupScanException ex)
            {
                // 现场 PLC 暂未写 DB22 托盘码：DB22 为空且相机码与任务一致时临时放行，留 High 日志。
                if (string.IsNullOrEmpty(ex.PlcCode) && ex.TcpCode == task.palletno)
                {
                    task.pickuprgvcode = "";
                    task.pickuptcpcode = ex.TcpCode;
                    task.flowstep = nextStep;
                    await ClearRgvCommandAsync(task, false, token);
                    WritePickupScanWarning(task, ex.TcpCode, "DB22托盘码为空，临时以相机码核验通过");
                    return;
                }
                WritePickupScanLog(task, ex.PlcCode, ex.TcpCode, "接货扫码异常：" + ex.Message, false);
                RaisePickupFault(task, 2, ex.PlcCode, ex.TcpCode, ex.Message);
                return;
            }
            // PLC 字段值和车载相机 ASCII 回包解码值分别落库，供自动比对和前端人工核对。
            task.pickuprgvcode = scanned.PlcCode;
            task.pickuptcpcode = scanned.TcpCode;
            if (task.pickuprgvcode == task.palletno && task.pickuptcpcode == task.palletno)
            {
                task.flowstep = nextStep;
                await ClearRgvCommandAsync(task, false, token);
                WritePickupScanLog(task, scanned.PlcCode, scanned.TcpCode, "接货扫码核验一致", true);
                return;
            }
            WritePickupScanLog(task, scanned.PlcCode, scanned.TcpCode, "接货扫码核验不一致", false);
            RaisePickupFault(task, 1, scanned.PlcCode, scanned.TcpCode, "接货托盘码核验不一致");
        }

        /// <summary>接货或送货完成后才清 DB21；清理失败只记录报警，不阻塞本阶段业务推进。</summary>
        private async Task ClearRgvCommandAsync(TaskInfo task, bool delivery, CancellationToken token)
        {
            try { await Rgv.ClearCompletedStageAsync(task.rgvno, checked((int)task.id), delivery, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ReportAlarm(task, "任务 " + task.taskno + " 清理RGV任务报文失败：" + ex.Message);
            }
        }

        private void RaisePickupFault(TaskInfo task, int type, string? rgvCode, string? tcpCode, string reason)
        {
            task.pickupfault = type;
            task.pickuprgvcode = rgvCode;
            task.pickuptcpcode = tcpCode;
            task.pickupcorrectedcode = null;
            task.pickupresetstep = -1;
            task.status = 6;
            task.lasterror = reason;
            ReportAlarm(task, "任务 " + task.taskno + " " + reason);
        }

        /// <summary>
        /// 人工核验接货异常：重新触发相机扫码，或手动输入 TCP 托盘号，或用车辆实时 DB22 托盘码一键核验；
        /// 核验通过后才进入复位和重发流程。
        /// </summary>
        /// <param name="useRgvPalletNo">true 时以车辆实时返回的 DB22 托盘码作为核验结果，不需要人工输入。</param>
        public async Task QueuePickupResetAsync(long id, string? correctedCode, bool rescan, CancellationToken token,
            bool useRgvPalletNo = false)
        {
            await TaskGate.WaitAsync(token);
            try
            {
                TaskInfo? task = await FindTaskAsync(id);
                // 自动异常指令尚未完成(-1/-2)时也允许人工接管：直接进入已核验步骤，
                // 后续仍由步骤1校验车辆在安全检查口停稳后才继续复位重发。
                if (task == null || task.pickupfault == 0)
                    throw new InvalidOperationException("当前任务未处于接货异常状态");

                if (useRgvPalletNo)
                {
                    // 一键核验：现场已目视确认车上托盘，这里只用车辆实时返回的 DB22 托盘码，不取缓存。
                    RgvSnapshot snapshot = await Rgv.RefreshAsync(task.rgvno, token);
                    if (!snapshot.IsFresh || !snapshot.Connected || snapshot.Status is not { GoodsState: 2 })
                        throw new InvalidOperationException("等待" + task.rgvno + "在安全检查口停稳并确认载货");
                    correctedCode = snapshot.Feedback?.PalletNo?.Trim() ?? "";
                    if (correctedCode.Length == 0)
                        throw new ArgumentException("车辆未返回托盘码，请重新扫码核验或人工输入托盘号");
                    rescan = false;
                }

                string verified;
                if (rescan)
                {
                    // 异常点人工重新触发扫码，不参考接货/送货申请。
                    verified = (await Rgv.ScanPalletAtFaultAsync(task.rgvno, checked((int)task.id), token))?.Trim() ?? "";
                    if (verified.Length == 0 || verified != task.palletno)
                        throw new ArgumentException("重新扫码的 TCP 托盘号" + (verified.Length == 0 ? "为空" : "为 " + verified)
                            + "，与任务托盘号 " + task.palletno + " 不一致，请人工核对");
                }
                else
                {
                    correctedCode = correctedCode?.Trim();
                    if (string.IsNullOrEmpty(correctedCode))
                        throw new ArgumentException("请输入人工核验后的托盘号");
                    // 人工核验输入优先：以现场核对的托盘号为准，并更新任务托盘号。
                    verified = correctedCode;
                    if (verified != task.palletno)
                    {
                        string oldPallet = task.palletno;
                        WritePickupScanWarning(task, verified,
                            "人工核验托盘号与任务托盘号不一致，以人工核验为准，任务托盘号 " + oldPallet + " → " + verified);
                        task.palletno = verified;
                    }
                }

                task.pickuptcpcode = verified;
                task.pickupcorrectedcode = verified;
                task.pickupresetstep = 1;
                task.lasterror = "人工核验通过，等待RGV复位后重发";
                await SaveAsync(task);
            }
            finally { TaskGate.Release(); }
        }

        private Task ProcessPickupFaultAsync(TaskInfo task, CancellationToken token)
        {
            if (task.pickupresetstep == 0) return Task.CompletedTask;
            return AdvanceTaskAsync(task, async () =>
            {
                int vehicleTask = checked((int)task.id);
                switch (task.pickupresetstep)
                {
                    case -1:
                        // 先发异常响应 2，再发避让任务 1；车辆去安全检查口，全程保持载货不卸托盘。
                        await Rgv.ReportPickupFaultAsync(task.rgvno, vehicleTask, token);
                        task.avoidanceposition = 1;
                        task.pickupresetstep = -2;
                        task.lasterror = "接货扫码异常，正在前往安全检查口";
                        break;
                    case -2:
                        // 置 PLC 异常标志后停止推进，任务等待人工复核托盘二维码。
                        await WriteIntAsync(WriteDb(), PickupPlcFaultOffset(task.rgvno), 1, token);
                        task.pickupresetstep = 0;
                        task.lasterror = "已到安全检查口，等待人工复核托盘二维码";
                        break;
                    case 1:
                        RgvSnapshot parked = await Rgv.RefreshAsync(task.rgvno, token);
                        if (!parked.IsFresh || !parked.Connected
                            || parked.Status is not { RunState: 0, GoodsState: 2 } stopped
                            || stopped.TaskNo != task.id)
                            throw new InvalidOperationException("等待原车载任务在安全检查口停稳");
                        // 该点位由 WCS 持有，无 PLC 清零握手。
                        await WriteIntAsync(WriteDb(), PickupPlcFaultOffset(task.rgvno), 0, token);
                        task.pickupresetstep = 2;
                        break;
                    case 2:
                        // 人工核验已通过；本站群安全门必须先复位（门关闭、状态标志位清0）才能给小车发复位3。
                        await RequireSafetyDoorResetAsync(task, token);
                        await Rgv.RequestPickupResetAsync(task.rgvno, vehicleTask, token);
                        task.pickupresetstep = 3;
                        task.lasterror = "已发复位，等待RGV申请重发";
                        break;
                    case 3:
                        // 先完成重发前的准备（WMS产品资料、DB500产品区），期间保持DB21复位3
                        // 和RGV重发申请1。此前先清复位3再准备，准备耗时期间DB22.14回0，
                        // 搬运任务一直没下发，任务卡在等待重发申请。
                        if (task.businesstype == 1)
                        {
                            DestackerStationSetting? setting = await Db.Queryable<DestackerStationSetting>()
                                .FirstAsync(x => x.StationNo == task.stationno);
                            if (setting == null) throw new InvalidOperationException("缺少拆垛工位设置：" + task.stationno);
                            await PrepareInboundDeliveryAsync(task, setting, token);
                        }
                        // 重发前再次确认安全门已复位，防止准备期间安全门又被打开。
                        await RequireSafetyDoorResetAsync(task, token);
                        // 准备就绪后再确认重发申请并立即下发。异常恢复必须等重发申请14=1，
                        // 不能只参考接货或送货申请。
                        RgvSnapshot snapshot = await Rgv.RefreshAsync(task.rgvno, token);
                        // 优先等 DB22.14=1 重发申请；部分车复位后只发送货申请（DB22.13=1）且不再置重发位，
                        // 此时任务号与载货状态已确认，兼容送货申请恢复产线，避免异常永久卡住。
                        bool resendReady = snapshot.Feedback?.ResendRequest == 1
                            || snapshot.Feedback?.DeliverRequest == 1;
                        if (!snapshot.IsFresh || !snapshot.Connected
                            || snapshot.Status is not { GoodsState: 2, RunState: 0 } current
                            || current.TaskNo != task.id || !resendReady)
                            throw new InvalidOperationException("等待RGV复位后请求重发（DB22.14=1）");
                        // 不清复位回执3，直接下发：同一次报文里把响应3→0并写入任务号和目的地，
                        // 避免RGV看到“已复位但没有搬运任务”而清掉重发申请。
                        int destination = task.businesstype == 2 ? task.targetstation : task.stationno;
                        await SendRgvAsync(task, destination, true, 7, token, resend: true);
                        if (task.flowstep != 7)
                        {
                            // 重发握手丢失时回到步骤2补发复位3，等待RGV重新上报DB22.14=1；
                            // 处于待核对(10)时保留证据等人工核对，不重复置复位。
                            if (task.status != 10) task.pickupresetstep = 2;
                            throw new InvalidOperationException(string.IsNullOrEmpty(task.lasterror)
                                ? "等待RGV接收重发任务" : task.lasterror);
                        }
                        task.pickupfault = 0;
                        task.pickupresetstep = 0;
                        task.pickupcorrectedcode = null;
                        task.lasterror = "";
                        break;
                }
            }, token);
        }

        private int PickupPlcFaultOffset(string vehicle)
            => DestackerGroupProfile.RgvFaultOffset(Profile.RgvIndex(vehicle));

        /// <summary>
        /// 异常恢复前确认本站群安全门已复位：门状态必须为关闭(0)，
        /// 并把安全门状态标志位清0；门打开时保持等待，不允许复位小车或重发任务。
        /// </summary>
        private async Task RequireSafetyDoorResetAsync(TaskInfo task, CancellationToken token)
        {
            int block = Profile.BlockIndexForStation(task.stationno);
            int stationGroup = Profile.StationBases[block];
            int statusOffset = DestackerGroupProfile.SafetyDoorStatusOffset(block);
            int flagOffset = DestackerGroupProfile.SafetyDoorFlagOffset(block);
            short status = await ReadIntAsync(ReadDb(), statusOffset, token);
            if (status != 0)
                throw new InvalidOperationException("等待" + stationGroup + "站群安全门关闭（DB600."
                    + statusOffset + "=" + status + "，1=打开）");
            short flag = await ReadIntAsync(ReadDb(), flagOffset, token);
            if (flag == 0) return;
            await WriteIntAsync(ReadDb(), flagOffset, 0, token);
            WritePlcDetail(LogRiskLevel.Medium, "安全门",
                "安全门复位：" + stationGroup + "站群状态标志位 " + flag + "→0",
                "DB600." + flagOffset + "：" + flag + "→0；门状态 DB600." + statusOffset + "=0（关闭）",
                task.palletno);
        }

        // 送达安全口后留存异常任务，现场核对实物、RGV 和拆垛机状态再处理原申请。
        private async Task ProcessMismatchAsync(TaskInfo task, CancellationToken token)
        {
            if (task.flowstep == 51)
            {
                task.targetstation = task.exceptionstation;
                await SendRgvAsync(task, task.exceptionstation, true, 52, token);
                return;
            }
            if (!await Traffic.IsDeliveredAsync(task, token))
                throw new InvalidOperationException("等待RGV送达安全口");
            await ClearRgvCommandAsync(task, true, token);
            // 子任务先取消。数据库失败时仍留在 52 等下一轮补存，原出盘不会被放行。
            if (task.businesstype == 1)
            {
                await Db.Updateable<TaskInfo>().SetColumns(x => x.status == 9)
                    .Where(x => x.parenttaskid == task.id && x.status == 0).ExecuteCommandAsync();
            }
            task.vehicleassigned = false;
            task.flowstep = 101;
            task.status = 9;
            task.lasterror = "已送安全口，请人工核验托盘码及原PLC申请";
        }

        /// <summary>
        /// 出盘目的地是否可接收；不可接收时把具体原因写入任务反馈，前端可直接看到等待原因。
        /// 零拆的 WMS 上报校验由 <see cref="PendingDestackScanReportAsync"/> 统一处理（含台账回执兜底），
        /// 这里只判断目的地是否就绪。
        /// </summary>
        private async Task<bool> OutTargetReadyAsync(TaskInfo task, CancellationToken token)
        {
            // 零拆固定回拣选口；整拆送叠盘机。
            if (task.wholepallet == 2)
            {
                if (await PickReadyAsync(task.targetstation, token)) return true;
                task.lasterror = "等待拣选口" + task.targetstation + "空闲且托盘号为空";
                return false;
            }

            StackerState state = await BusinessIo(task.targetstation, 3).ReadStackAsync(token);
            if (state.InAllowed && !state.InDone && !state.RequestOut && state.RequestFlag == 0) return true;

            List<string> reasons = new List<string>();
            if (!state.InAllowed) reasons.Add("未允许进盘");
            if (state.InDone) reasons.Add("上一托进盘未完成");
            if (state.RequestOut) reasons.Add("有待回库空盘组");
            if (state.RequestFlag != 0) reasons.Add("空盘组申请标志=" + state.RequestFlag);
            task.lasterror = "等待叠盘机" + task.targetstation + "进盘（" + string.Join("，", reasons)
                + "；当前托盘数=" + state.PalletCount + "）";
            return false;
        }

        /// <summary>同组另一个拆垛位：左侧尾号5 ↔ 右侧尾号6，始终留在同一站群内。</summary>
        private static int SiblingInboundStationNo(int stationNo)
            => stationNo % 100 == 5 ? stationNo + 1 : stationNo - 1;

        /// <summary>读取同组另一个拆垛位的 DB600 入盘申请块，用于按空闲拆垛位分配顶升位托盘。</summary>
        private async Task<DestackerStationState?> ReadSiblingInboundAsync(int stationNo, CancellationToken token)
        {
            DestackerStationIo? sibling = FindInboundStation(SiblingInboundStationNo(stationNo));
            return sibling == null ? null : await sibling.ReadAsync(token);
        }

        /// <summary>取该侧当前申请的顶升位托盘号；无申请返回空串。</summary>
        private static string RequestedPallet(DestackerStationState? state)
            => state != null && state.RequestFlag == 1 ? state.LiftPalletNo : "";

        /// <summary>
        /// 清该侧入盘申请0。PLC 先写托盘号再置申请标志，申请为1时托盘号必然有效，
        /// 因此只清托盘号与本托完全一致的一侧，托盘号不同或为空都不动，避免误清另一侧新申请。
        /// </summary>
        private async Task ClearInboundRequestAsync(int stationNo, string palletNo, CancellationToken token)
        {
            DestackerStationIo? io = FindInboundStation(stationNo);
            if (io == null) return;
            DestackerStationState state = await io.ReadAsync(token);
            if (state.RequestFlag != 1 || state.LiftPalletNo != palletNo) return;
            await io.ClearRequestAsync(token);
        }

        /// <summary>用本拆垛位申请的托盘号匹配同站群两个顶升位的实物托盘号。</summary>
        private async Task<int> FindPickupStationAsync(int destacker, string palletNo, CancellationToken token)
        {
            int block = Profile.BlockIndexForStation(destacker);
            int stationGroup = Profile.StationBases[block];
            int firstStation = stationGroup * 100 + 2;

            // DB600 工位实时托盘区。每组两个 String[10] 连续存放，一次读取同一组的 24 字节。
            byte[] pallets = await ReadAsync(ReadDb(), DestackerGroupProfile.PickupPalletOffset(block), 24, token);
            bool firstMatches = S7Codec.ReadPalletNo(pallets, 0) == palletNo;
            bool secondMatches = S7Codec.ReadPalletNo(pallets, 12) == palletNo;
            if (firstMatches && secondMatches)
                throw new InvalidOperationException("同站群两个顶升位托盘号重复，请核对实物：" + palletNo);
            if (firstMatches) return firstStation;
            if (secondMatches) return firstStation + 1;
            return 0;
        }

        private async Task<bool> PickReadyAsync(int station, CancellationToken token)
        {
            // DB600 拣选口空闲 Bool 与工位托盘号 String[10] 分属两段，均取目标拣选口的值。
            int block = Profile.BlockIndexForStation(station);
            int db = ReadDb();
            byte[] status = await ReadAsync(db, DestackerGroupProfile.PickIdleOffset(block), 1, token);
            byte[] pallet = await ReadAsync(db, DestackerGroupProfile.PickPalletOffset(block), 12, token);
            bool idle = S7Codec.ReadBool(status, 0, 0);
            // DB600 工位托盘号以长度字节为准：长度 0 表示空槽，字符区残留不计为有货。
            string palletNo = S7Codec.ReadString(pallet, 0, 10);
            return idle && palletNo.Length == 0;
        }

        private async Task<int> StackExceptionStationAsync(TaskInfo task)
        {
            // 空盘组没有拆垛站设置。使用对应车的安全口配置。
            int station = task.targetstation + 4;
            DestackerStationSetting? setting = await Db.Queryable<DestackerStationSetting>()
                .FirstAsync(x => x.StationNo == station);
            return setting?.ExceptionStation ?? 0;
        }

        private int RequireExceptionStation(DestackerStationSetting setting)
        {
            if (setting.ExceptionStation is not > 0) throw new InvalidOperationException("请配置安全口");
            return setting.ExceptionStation.Value;
        }

        /// <summary>接货核验通过后准备送拆垛位：查询 WMS 产品资料并缓存；产品区等 PLC 产品申请后再写。</summary>
        private async Task PrepareInboundDeliveryAsync(TaskInfo task, DestackerStationSetting setting,
            CancellationToken token)
        {
            if (task.plcdata == null)
            {
                WmsPalletResponse pallet = await PollPalletAsync(task, token);
                if (!string.IsNullOrWhiteSpace(pallet.OrderNo)) task.orderno = pallet.OrderNo;
                StoreProduct(task, pallet, setting);
            }
            // 不在入盘阶段主动写 PLC 产品区：等 PLC 发起产品信息申请后，由“PLC产品申请”任务统一回复。
        }

        private async Task<WmsPalletResponse> PollPalletAsync(TaskInfo task, CancellationToken token)
        {
            if (!_palletQueries.TryGetValue(task.id, out var pending) || pending.Session.IsCancellationRequested)
            {
                pending = (QueryPalletAsync(task.orderno, task.palletno, task.stationno, token), token);
                _palletQueries[task.id] = pending;
                _ = pending.Result.ContinueWith(faulted => _ = faulted.Exception,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            if (!pending.Result.IsCompleted)
                throw new InvalidOperationException("等待 WMS 返回托盘 " + task.palletno);

            _palletQueries.Remove(task.id);
            return await pending.Result;
        }

        private async Task<WmsPalletResponse> QueryPalletAsync(string orderNo, string palletNo, int station, CancellationToken token)
        {
            WmsPalletResponse? pallet = await Wms.QueryPalletAsync(orderNo, palletNo, station, token);
            if (pallet == null) throw new InvalidOperationException("等待WMS返回托盘 " + palletNo);
            if (pallet.Code != "0" || pallet.PalletCode != palletNo)
                throw new InvalidOperationException("WMS托盘查询失败或托盘号不一致");
            return pallet;
        }

        /// <summary>
        /// 组织发送给拆垛位的 58 字节产品区：产品箱码 + 产品信息、箱数、拆垛数量、纸箱尺寸和抓取偏移。
        /// 监管码开关按 WMS 扫码要求（国内需监管码、国外关闭追溯）；箱码和三期开关取工位设置。
        /// </summary>
        private static void StoreProduct(TaskInfo task, WmsPalletResponse pallet, DestackerStationSetting setting)
        {
            bool scanRequired = pallet.ScanRequired ?? (pallet.IsExport.HasValue
                ? !pallet.IsExport.Value : throw new InvalidOperationException("WMS 托盘资料缺少扫码要求"));
            if (pallet.WholePallet == 1 && pallet.DestackBoxCount != pallet.PalletBoxCount)
                throw new InvalidOperationException("整拆计划箱数必须与托盘箱数一致");
            if (pallet.ProductBoxCode.Length > 10 || HasNonAscii(pallet.ProductBoxCode))
                throw new InvalidOperationException("产品箱码必须符合PLC String[10]");
            byte[] payload = new byte[58];
            S7Codec.WriteString(payload, 0, pallet.ProductBoxCode, 10);
            DestackerStationIo.BuildPayload(pallet, setting).CopyTo(payload, 12);
            // 扫码开关按托盘模式显式下发，不依赖工位配置：
            // 国内模式（关联托盘、逐箱上报监管码）只开追溯码；国外模式开扫箱码和扫三期。
            S7Codec.WriteInt16(payload, 52, scanRequired ? (short)0 : (short)1);
            S7Codec.WriteInt16(payload, 54, scanRequired ? (short)1 : (short)0);
            S7Codec.WriteInt16(payload, 56, scanRequired ? (short)0 : (short)1);
            task.plcdata = payload;
            task.wmsoutboundtaskid = pallet.WmsTaskId;
            task.wmsunit = pallet.Unit;
            task.wmsscanrequired = scanRequired;
            task.wmsconfirmedquantity = pallet.ConfirmedQuantity;
            task.wholepallet = pallet.WholePallet!.Value;
            task.boxcount = pallet.PalletBoxCount!.Value;
            task.destackboxcount = pallet.DestackBoxCount!.Value;
            task.productinfo = pallet.ProductType!.Value;
            task.pallettype = pallet.PalletType.GetValueOrDefault();
        }

        private int InspectionOffset(int station)
            => DestackerGroupProfile.ScanOffset(Profile.BlockIndexForStation(station));

        private bool PlcReady() => Plc.GetStatus(PlcCode) is { IsConnected: true, HeartbeatHealthy: true };
        private int ReadDb() => Plc.GetConfig(PlcCode)?.ReadDbNumber ?? throw new InvalidOperationException("读DB未配置");
        private int WriteDb() => Plc.GetConfig(PlcCode)?.WriteDbNumber ?? throw new InvalidOperationException("写DB未配置");

        private async Task<byte[]> ReadAsync(int db, int offset, int length, CancellationToken token)
        {
            PlcReadResult read = await Plc.ReadDbAsync(PlcCode, db, offset, length, token, false);
            if (!read.Success || read.Data.Length != length)
                throw new IOException("读取PLC失败 " + read.ErrorMessage);
            return read.Data;
        }

        private async Task<short> ReadIntAsync(int db, int offset, CancellationToken token)
        {
            return S7Codec.ReadInt16(await ReadAsync(db, offset, 2, token), 0);
        }

        private async Task WriteIntAsync(int db, int offset, short value, CancellationToken token)
        {
            byte[] data = new byte[2];
            S7Codec.WriteInt16(data, 0, value);
            PlcWriteResult write = await Plc.WriteDbAsync(PlcCode, db, offset, data, token);
            if (!write.Success) throw new IOException("写入PLC失败 " + write.ErrorMessage);
        }

        private async Task<bool> CanAcceptRequestAsync(int station, int businessType, string? palletNo)
        {
            TaskInfo? failed = await Db.Queryable<TaskInfo>().Where(x => x.stationno == station && x.groupno == GroupNo
                && x.businesstype == businessType && x.status == 9 && x.flowstep == 101)
                .OrderByDescending(x => x.id).FirstAsync();
            if (failed == null) return true;
            if (palletNo == failed.palletno) return false;

            // PLC已撤回原申请或换托，原托盘号之后重新申请时可以正常接单。
            await Db.Updateable<TaskInfo>().SetColumns(x => x.flowstep == 102).Where(x => x.id == failed.id).ExecuteCommandAsync();
            return true;
        }

        protected override bool SupportsFlowVersion(int version) => version == FlowVersion;

        private void RequireCurrentVersion(TaskInfo task)
        {
            if (!SupportsFlowVersion(task.flowversion))
                throw new InvalidOperationException(PlcCode + "旧任务需要核对现场后处置，新旧点位不同");
        }

        private TaskInfo NewTask(int station, int type, string source, string pallet)
        {
            DateTime now = DateTime.Now;
            return new TaskInfo
            {
                taskno = "WCS" + Guid.NewGuid().ToString("N"),
                stationno = station,
                groupno = GroupNo,
                businesstype = type,
                source = source,
                palletno = pallet,
                status = 2,
                flowversion = FlowVersion,
                createtime = now,
                updatetime = now
            };
        }
    }
}
