using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Model.Dtos;
using Model.Entities;
using Model.PLC;
using Model.RGV;
using Model.Tasks;
using Service.Protocol;
using SqlSugar;
using System.Text.Json;

namespace Service.Tasks
{
    /// <summary>
    /// 四台拆垛 PLC 共用的 2026-12-04 业务流程（flowversion=3）。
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

        protected DestackerGroupProfile Profile { get; }

        protected DestackerFlowBusiness(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic, DestackerGroupProfile profile)
            : base(db, plc, rgv, wms, logs, traffic, profile.GroupNo, profile.PlcCode)
        {
            Profile = profile;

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
            DestackerStationSetting? setting =
                await Db.Queryable<DestackerStationSetting>().FirstAsync(x => x.StationNo == io.StationNo);
            if (setting == null || !setting.Enabled)
                return;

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
                    if (current.RequestFlag == 0 || current.RequestFlag == 1 && current.PalletNo != acknowledgement.palletno)
                        acknowledgement.status = 2;
                }
                await AdvanceStationTaskAsync(acknowledgement, io, setting, token);
                return acknowledgement.businesstype == 2 && acknowledgement.flowstep is 9 or 100
                    ? acknowledgement : null;
            }

            DestackerOutRequest outRequest = await BusinessIo(io.StationNo, 2).ReadOutAsync(token);
            bool hasOut = outRequest.RequestOut && outRequest.RequestFlag == 1 && !string.IsNullOrWhiteSpace(outRequest.PalletNo);
            string? outPallet = outRequest.RequestFlag == 1 ? outRequest.PalletNo : null;
            await CloseWithdrawnRequestsAsync(active, 2, outPallet);
            if (await CanAcceptRequestAsync(io.StationNo, 2, outPallet) && hasOut)
            {
                TaskInfo? outbound = FindOutboundTask(active, outRequest.PalletNo);
                bool emptyConfirmed = HasEmptyConfirmed(inspections, outRequest.PalletNo);
                if (outbound == null)
                {
                    outbound = NewTask(io.StationNo, 2, "PLC拆垛出盘", outRequest.PalletNo);
                    outbound.rgvno = setting.RgvCode;
                    outbound.pickupstation = io.StationNo;
                    outbound.exceptionstation = RequireExceptionStation(setting);
                    if (emptyConfirmed)
                        outbound.zeroremainderstate = EmptyPalletConfirmed;
                    outbound.flowstep = 1;
                    await Db.Insertable(outbound).ExecuteCommandAsync();
                    WritePlcTrigger("PLC 出盘申请触发拆垛出盘", io.StationNo, outRequest.PalletNo);
                }
                if (outRequest.WholePallet == 2 && outRequest.RemainingBoxes == 0
                    && emptyConfirmed && outbound.status == 6 && outbound.flowstep == 1 && outbound.zeroremainderstate == 1)
                {
                    outbound.zeroremainderstate = EmptyPalletConfirmed;
                    outbound.status = 2;
                }
                await AdvanceStationTaskAsync(outbound, io, setting, token);
                return null;
            }

            DestackerStationState state = await io.ReadAsync(token);
            string? inPallet = state.RequestFlag == 1 ? state.LiftPalletNo : null;
            await CloseWithdrawnRequestsAsync(active, 1, inPallet);
            if (await CanAcceptRequestAsync(io.StationNo, 1, inPallet) && state.Idle
                && !string.IsNullOrWhiteSpace(inPallet))
            {
                TaskInfo? inbound = FindInboundTask(active, inPallet);
                if (inbound != null) await AdvanceStationTaskAsync(inbound, io, setting, token);
                else await AcceptInboundAsync(io, setting, inPallet, token);
            }
            return null;
        }

        private async Task CloseWithdrawnRequestsAsync(List<TaskInfo> active, int businessType, string? palletNo)
        {
            foreach (TaskInfo task in active)
            {
                if (task.businesstype != businessType || task.status == 10 || task.vehicleassigned
                    || task.palletno == palletNo)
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
                    throw new InvalidOperationException("产品信息申请缺少托盘号");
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
            else
            {
                inspection.status = 9;
                inspection.lasterror = "PLC 已完成出盘，拆垛检验待人工核对";
                ReportAlarm(inspection, inspection.lasterror);
            }
            await SaveAsync(inspection);
        }

        private async Task AcceptInboundAsync(DestackerStationIo io, DestackerStationSetting setting, string palletNo,
            CancellationToken token)
        {
            int pickupStation = await FindPickupStationAsync(io.StationNo, palletNo, token);
            if (pickupStation == 0) return;

            // 同站群两个拆垛位共用顶升位，同一托盘已有未结束的入盘或出盘任务时只处理原任务。
            int stationGroupStart = io.StationNo / 100 * 100;
            if (await Db.Queryable<TaskInfo>().AnyAsync(x => x.groupno == GroupNo
                && (x.stationno == stationGroupStart + 5 || x.stationno == stationGroupStart + 6)
                && x.palletno == palletNo && x.status != 8 && x.status != 9
                && (x.businesstype == 1 && x.source != "PLC产品申请" && x.flowstep >= 4 && x.flowstep <= 8
                    || x.businesstype == 2 && x.vehicleassigned))) return;

            TaskInfo inbound = NewTask(io.StationNo, 1, "PLC拆垛入盘", palletNo);
            inbound.orderno = setting.OrderNo;
            inbound.rgvno = setting.RgvCode;
            inbound.pickupstation = pickupStation;
            inbound.targetstation = io.StationNo;
            inbound.exceptionstation = RequireExceptionStation(setting);
            inbound.flowstep = 4;
            await Db.Insertable(inbound).ExecuteCommandAsync();
            WritePlcTrigger("PLC 入盘申请触发拆垛入盘", io.StationNo, palletNo);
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
                case 4: // 发接货命令前复核本侧申请和实物来源。DB600.DBX2.1 为 RGV/PLC 交互，WCS 不判定。
                    DestackerStationState state = await io.ReadAsync(token);
                    if (!state.Idle || state.RequestFlag != 1 || state.LiftPalletNo != task.palletno)
                        throw new InvalidOperationException("等待原托盘申请及本侧拆垛位空闲");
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
                case 6: // 2026-12-04 无允许进盘/完成位：本侧空闲且申请仍属本托后写产品并送货。
                    state = await io.ReadAsync(token);
                    if (!state.Idle || state.RequestFlag != 1 || state.LiftPalletNo != task.palletno)
                        throw new InvalidOperationException("等待本侧拆垛位空闲及入盘申请");
                    if (task.plcdata == null)
                    {
                        WmsPalletResponse pallet = await PollPalletAsync(task, token);
                        if (!string.IsNullOrWhiteSpace(pallet.OrderNo)) task.orderno = pallet.OrderNo;
                        StoreProduct(task, pallet, setting);
                    }
                    await RequireProductSlotAsync(task, token);
                    await ProductWriter(task.stationno).WritePayloadAsync(task.plcdata!, token);
                    await SendRgvAsync(task, task.stationno, true, 7, token);
                    break;
                case 7: // 只等 RGV 实际送达拆垛位，不再读进盘完成位。
                    if (!await Traffic.IsDeliveredAsync(task, token))
                        throw new InvalidOperationException("等待RGV送达拆垛位");
                    task.vehicleassigned = false;
                    task.flowstep = 8;
                    break;
                case 8: // 入盘申请属于拆垛位，按原托盘核对后清本侧申请 Int。
                    state = await io.ReadAsync(token);
                    if (state.RequestFlag != 0 && (state.RequestFlag != 1 || state.LiftPalletNo != task.palletno))
                        throw new InvalidOperationException("拆垛位入盘申请已变化，请核对后清除");
                    if (state.RequestFlag == 1) await io.ClearRequestAsync(token);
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
                    await RequireProductSlotAsync(task, token);
                    // 期间本工位可能处理过另一次产品申请，重新写入本托数据后再提交。
                    if (task.plcdata == null) throw new InvalidOperationException("拆垛检验缺少本托产品数据");
                    await ProductWriter(task.stationno).WritePayloadAsync(task.plcdata, token);
                    task.destackingstartedat = DateTime.Now;
                    await PublishAsync(task, ProductWriter(task.stationno), 91, token);
                    break;
                case 91:
                    if (await ProductWriter(task.stationno).ReadReceiptAsync(token) != 0)
                        throw new InvalidOperationException("等待PLC接收产品数据");
                    task.status = 3;
                    task.flowstep = 92;
                    break;
                case 92: // 计划、PLC 实际数量、视觉数量一致且 WMS 确认后方可判合格。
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
                        && (x.flowstep == 91 || x.flowstep == 112 || x.flowstep == 113 || x.pendingnextstep == 91)));
            if (occupied || await ProductWriter(task.stationno).ReadReceiptAsync(token) != 0)
                throw new InvalidOperationException("等待本侧PLC产品信息接收完成");
        }

        private async Task FinishInspectionAsync(TaskInfo task, string message)
        {
            List<ScanRecord> scans = await ReadDestackScansAsync(task);
            long[] scanIds = new long[scans.Count];
            for (int i = 0; i < scans.Count; i++) scanIds[i] = scans[i].id;
            if (scanIds.Length != 0)
            {
                await Db.Updateable<ScanRecord>().SetColumns(x => x.processstatus == "处理完成")
                    .SetColumns(x => x.processmessage == message)
                    .Where(x => scanIds.Contains(x.id)).ExecuteCommandAsync();
            }
            task.flowstep = 100;
            task.status = 8;
        }

        private async Task CheckDestackAsync(TaskInfo task, CancellationToken token)
        {
            DestackerOutRequest request = await BusinessIo(task.stationno, 2).ReadOutAsync(token);
            // 计数在独立的 DB600 区域，按本侧地址读取 Int 后再做出盘和箱数判断。
            int block = Profile.BlockIndexForStation(task.stationno);
            bool right = DestackerGroupProfile.IsRightSide(task.stationno);
            task.actualdestackcount = await ReadIntAsync(ReadDb(),
                DestackerGroupProfile.DestackCountOffset(block, right), token);
            // 本工位拆垛完成托盘请求为真且申请 Int 为 1，才开始核对这一托。
            if (!request.RequestOut || request.RequestFlag != 1)
                throw new InvalidOperationException("等待本工位DB600拆垛完成信号");
            if (request.PalletNo != task.palletno || request.WholePallet != task.wholepallet)
                throw new InvalidOperationException("拆垛完成申请与当前任务的托盘或整拆模式不一致");

            RequireDestackRemainder(task, request);

            List<ScanRecord> scans = await ReadDestackScansAsync(task);
            // 优先用箱码去重，视觉未读取箱码时使用监管码。两个标识均未读取时保留这条采集记录。
            List<ScanRecord> uniqueScans = new List<ScanRecord>();
            HashSet<string> scanKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (ScanRecord scan in scans)
            {
                string key;
                if (scan.internalcode != "0" && scan.internalcode.Length != 0)
                    key = "箱码:" + scan.internalcode;
                else if (scan.tracecode != "0" && scan.tracecode.Length != 0)
                    key = "监管码:" + scan.tracecode;
                else
                    key = "记录:" + scan.id;
                if (scanKeys.Add(key)) uniqueScans.Add(scan);
            }
            int okScanCount = 0;
            foreach (ScanRecord scan in uniqueScans)
            {
                if (scan.recognitionstatus == "OK") okScanCount++;
            }
            task.visionscancount = okScanCount;

            bool hasNg = false;
            foreach (ScanRecord scan in scans)
            {
                if (scan.recognitionstatus == "NG")
                {
                    hasNg = true;
                    break;
                }
            }
            bool remainderMatches = request.RemainingBoxes == task.boxcount - task.destackboxcount
                || request.RemainingBoxes == 0 && task.zeroremainderstate == EmptyPalletConfirmed;
            bool plcCountMatches = task.actualdestackcount == task.destackboxcount;
            // PLC 发出出盘申请后，视觉仍可能在上报。PLC 数量和余箱均正确时，等本托盘的记录到齐。
            if (!hasNg && plcCountMatches && remainderMatches && task.visionscancount < task.destackboxcount)
                throw new InvalidOperationException("等待本站群当前托盘的视觉扫码达到计划数量");

            bool countsMatch = plcCountMatches && task.visionscancount == task.destackboxcount;
            if (hasNg || !countsMatch || !remainderMatches)
            {
                task.inspectionresult = 2;
                ReportAlarm(task, "视觉识别异常或计划、拆垛、扫码、余箱数不一致");
                task.flowstep = 93;
                return;
            }

            if (task.wmsscanrequired)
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
            DestackerOutRequest request = await BusinessIo(task.stationno, 2).ReadOutAsync(token);
            if (!request.RequestOut || request.RequestFlag != 1 || request.PalletNo != task.palletno)
            {
                task.status = 9;
                task.lasterror = "PLC 出盘申请已变更，拆垛检验结果待人工核对";
                ReportAlarm(task, task.lasterror);
                return;
            }
            if (task.wholepallet == 2)
            {
                // 发布前复核本侧余箱数，覆盖已排队的检验结果。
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
                && request.RequestOut && request.RequestFlag == 1
                && request.PalletNo == task.palletno && request.WholePallet == 2 && request.RemainingBoxes == 0)
            {
                // 余箱异常在 WCS 报警暂停。恢复后重新做检验，避免发布已排队的旧结果。
                task.inspectionresult = 0;
                task.flowstep = 92;
                RequirePartialRemainder(task, request.RemainingBoxes);
            }
        }

        /// <summary>
        /// 流程二/三：拆垛完成出盘。
        /// 余箱数为 0（整拆）送叠盘机，此过程不二次核对托盘码；
        /// 余箱数大于 0（零拆）送拣选口，接货时必须核验 RGV 与 TCP 托盘码。
        /// </summary>
        private async Task ProcessOutAsync(TaskInfo task, CancellationToken token)
        {
            PlcBusinessIo io = BusinessIo(task.stationno, 2);
            switch (task.flowstep)
            {
                case 1: // 按本站出盘申请确定路由及余箱数量。
                    DestackerOutRequest request = await io.ReadOutAsync(token);
                    if (!request.RequestOut || request.RequestFlag != 1 || request.PalletNo != task.palletno)
                        throw new InvalidOperationException("等待与本次托盘一致的出盘申请");
                    // 不再依赖父入盘任务链：parenttaskid 只保留追溯用途，放行和重发只看 PLC 当前申请。
                    task.wholepallet = request.WholePallet;
                    if (task.wholepallet is not (1 or 2) || request.RemainingBoxes < 0
                        || task.wholepallet == 1 && request.RemainingBoxes != 0)
                        throw new InvalidOperationException("PLC 出盘拆垛方式或剩余箱数异常，请核对本次申请");
                    // 零拆且余箱为 0 时，如果父任务/检验任务已不存在，直接采纳 PLC 申请作为空托确认，
                    // 避免前置任务链缺失导致出盘任务无法继续或重发。
                    if (task.wholepallet == 2 && request.RemainingBoxes == 0 && task.zeroremainderstate == 0)
                        task.zeroremainderstate = EmptyPalletConfirmed;
                    RequirePartialRemainder(task, request.RemainingBoxes);
                    task.boxcount = request.RemainingBoxes;
                    task.pallettype = (int)TaskGroupHelper.GetPalletType(task.palletno);
                    if (task.boxcount == 0)
                        await SelectOutStackerAsync(task);
                    else task.targetstation = TaskGroupHelper.GetPickStationByStation(task.stationno);
                    task.flowstep = 3;
                    task.status = 2;
                    break;
                case 3:
                    request = await io.ReadOutAsync(token);
                    if (!request.RequestOut || request.RequestFlag != 1 || request.PalletNo != task.palletno
                        || request.WholePallet != task.wholepallet)
                        throw new InvalidOperationException("拆垛出盘申请已变化");
                    if (task.wholepallet == 2 && request.RemainingBoxes <= 0
                        && (request.RemainingBoxes < 0 || task.zeroremainderstate != EmptyPalletConfirmed))
                    {
                        task.flowstep = 1; // 人工核对后，从出盘申请重新取数。
                        RequirePartialRemainder(task, request.RemainingBoxes);
                    }
                    if (request.RemainingBoxes != task.boxcount)
                        throw new InvalidOperationException("拆垛出盘余箱数已变化");
                    // 接货前按现行规则复核已排队任务的叠盘机目的地。
                    if (task.boxcount == 0) await SelectOutStackerAsync(task);
                    if (!await OutTargetReadyAsync(task, token) || !await CanUseRgvAsync(task)) return;
                    await SendRgvAsync(task, task.targetstation, false, 4, token);
                    break;
                case 4:
                    if (task.wholepallet == 1)
                    {
                        RgvSnapshot rgv = await Rgv.RefreshAsync(task.rgvno, token);
                        if (!rgv.IsFresh || rgv.Status?.TaskNo != task.id || rgv.Status.GoodsState != 2
                            || rgv.Feedback?.DeliverRequest != 1)
                            throw new InvalidOperationException("等待整拆任务接货及RGV申请送货");
                        task.flowstep = 6;
                    }
                    else await VerifyPickupAsync(task, token);
                    break;
                case 6:
                    RequirePartialRemainder(task, task.boxcount);
                    if (task.boxcount == 0) await SelectOutStackerAsync(task);
                    if (!await OutTargetReadyAsync(task, token)) return;
                    await SendRgvAsync(task, task.targetstation, true, 7, token);
                    break;
                case 7:
                    if (!await Traffic.IsDeliveredAsync(task, token))
                        throw new InvalidOperationException("等待拆垛出盘交接完成");
                    if (task.boxcount == 0 && !(await BusinessIo(task.targetstation, 3).ReadStackAsync(token)).InDone)
                        throw new InvalidOperationException("等待叠盘机空盘进盘完成");
                    task.vehicleassigned = false;
                    if (task.boxcount > 0) task.inboundtime ??= DateTime.Now;
                    task.flowstep = 8;
                    break;
                case 8:
                    RequirePartialRemainder(task, task.boxcount);
                    request = await io.ReadOutAsync(token);
                    if (request.RequestFlag != 1 || request.PalletNo == task.palletno)
                        await io.ClearOutAsync(task.palletno, token);
                    task.flowstep = task.boxcount == 0 ? 100 : 9;
                    if (task.flowstep == 100) task.status = 8;
                    break;
                default:
                    throw new InvalidOperationException("未知出盘步骤 " + task.flowstep);
            }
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
                if (state.RequestFlag == 0 || state.RequestFlag == 1 && state.PalletNos[14] != task.palletno)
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
            bool hasRequest = state.RequestOut && state.RequestFlag == 1 && state.TaskType == 1;
            if (!await CanAcceptRequestAsync(io.StationNo, 3, state.RequestFlag == 1 ? state.PalletNos[14] : null)
                || !hasRequest) return;
            if (state.PalletCount < 1 || state.PalletCount > 15
                || CountFilledPallets(state.PalletNos) != state.PalletCount
                || string.IsNullOrWhiteSpace(state.PalletNos[14]))
                throw new InvalidOperationException("空托盘组数量或底盘槽位不符合PLC申请");

            TaskInfo pickup = NewTask(io.StationNo, 3, "PLC空盘组入库", state.PalletNos[14]);
            pickup.pickupstation = io.StationNo;
            pickup.palletcount = state.PalletCount;
            pickup.flowstep = 3;
            for (int block = 0; block < Profile.BlockCount; block++)
            {
                int pick = Profile.StationBases[block] * 100 + 1;
                if (!await PickReadyAsync(pick, token)) continue;
                pickup.rgvno = Profile.RgvCodes[block];
                pickup.targetstation = pick;
                if (!await CanUseRgvAsync(pickup) || !(await Rgv.RefreshAsync(pickup.rgvno, token)).CanReceive) continue;
                int safeStation = await StackExceptionStationAsync(pickup);
                if (safeStation <= 0) continue;
                pickup.exceptionstation = safeStation;
                break;
            }
            if (pickup.exceptionstation == 0) return;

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

        private async Task ProcessStackAsync(TaskInfo task, PlcBusinessIo io, CancellationToken token)
        {
            switch (task.flowstep)
            {
                case 3:
                    // 接货前核对整组清单，保护下一次空盘组申请。
                    StackerState state = await io.ReadStackAsync(token);
                    string[] pallets = await StackPalletsAsync(task);
                    if (!state.RequestOut || state.RequestFlag != 1 || state.TaskType != 1 || state.PalletCount != task.palletcount
                        || !PalletNosEqual(state.PalletNos, pallets))
                        throw new InvalidOperationException("空盘组申请或托盘清单已变化");
                    if (!await PickReadyAsync(task.targetstation, token) || !await CanUseRgvAsync(task)) return;
                    await SendRgvAsync(task, task.targetstation, false, 4, token);
                    break;
                case 4:
                    await VerifyPickupAsync(task, token);
                    break;
                case 6:
                    if (!await PickReadyAsync(task.targetstation, token))
                        throw new InvalidOperationException("等待拣选口空闲");
                    await SendRgvAsync(task, task.targetstation, true, 7, token);
                    break;
                case 7:
                    if (!await Traffic.IsDeliveredAsync(task, token))
                        throw new InvalidOperationException("等待空盘组实际交接完成");
                    task.vehicleassigned = false;
                    task.inboundtime ??= DateTime.Now;
                    task.flowstep = 8;
                    break;
                case 8:
                    state = await io.ReadStackAsync(token);
                    pallets = await StackPalletsAsync(task);
                    if (state.RequestFlag != 0 && (state.PalletCount != task.palletcount
                        || !PalletNosEqual(state.PalletNos, pallets)))
                        throw new InvalidOperationException("空盘组申请已变化");
                    await io.ClearStackAsync(task.palletno, token);
                    task.flowstep = 9;
                    break;
                case 10: // WMS 已确认入库请求，等拣选口实际恢复空闲后结单。
                    if (!await PickReadyAsync(task.targetstation, token))
                        throw new InvalidOperationException("等待拣选口取走空盘组并恢复空闲");
                    task.flowstep = 100;
                    task.status = 8;
                    break;
                default:
                    throw new InvalidOperationException("未知空盘组回库步骤 " + task.flowstep);
            }
        }

        private static bool PalletNosEqual(string[] left, string[] right)
        {
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i]) return false;
            }
            return true;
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

        private static TaskInfo? FindInboundTask(List<TaskInfo> active, string palletNo)
        {
            foreach (TaskInfo task in active)
            {
                if (task.businesstype == 1 && task.source != "PLC产品申请" && task.status != 9
                    && task.flowstep == 4 && task.palletno == palletNo)
                    return task;
            }
            return null;
        }

        private static TaskInfo? FindProductReplyTask(List<TaskInfo> active)
        {
            foreach (TaskInfo task in active)
            {
                if (task.source == "PLC产品申请" && task.status != 9) return task;
            }
            return null;
        }

        private static int CountFilledPallets(string[] pallets)
        {
            int count = 0;
            foreach (string pallet in pallets)
            {
                if (pallet.Length != 0) count++;
            }
            return count;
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
        private async Task VerifyPickupAsync(TaskInfo task, CancellationToken token)
        {
            if (task.pickupcorrectedcode is { } corrected)
            {
                string current = await Rgv.ReadPalletNoAsync(task.rgvno, checked((int)task.id), token);
                if (current == corrected && current == task.palletno)
                {
                    task.pickuprgvcode = current;
                    task.flowstep = 6;
                    WritePickupScanLog(task, current, task.pickuptcpcode, "接货扫码核验一致（人工更正后）", true);
                    return;
                }
                WritePickupScanLog(task, current, task.pickuptcpcode, "接货扫码核验不一致（人工更正后）", false);
                RaisePickupFault(task, 1, current, task.pickuptcpcode, "现场更正后仍与 RGV 或任务托盘号不一致");
                return;
            }

            if (!_pickupScans.TryGetValue(task.id, out var pending) || pending.Session.IsCancellationRequested)
            {
                pending = (Rgv.ReadPickupCodesAsync(task.rgvno, checked((int)task.id), token), token);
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
                    task.flowstep = 6;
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
                task.flowstep = 6;
                WritePickupScanLog(task, scanned.PlcCode, scanned.TcpCode, "接货扫码核验一致", true);
                return;
            }
            WritePickupScanLog(task, scanned.PlcCode, scanned.TcpCode, "接货扫码核验不一致", false);
            RaisePickupFault(task, 1, scanned.PlcCode, scanned.TcpCode, "接货托盘码核验不一致");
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

        /// <summary>人工更正 TCP 条码，或确认识别异常后重新扫码。设备命令由本组轮询逐步复位。</summary>
        public async Task QueuePickupResetAsync(long id, string? correctedCode, bool rescan, CancellationToken token)
        {
            await TaskGate.WaitAsync(token);
            try
            {
                TaskInfo? task = await FindTaskAsync(id);
                if (task == null || task.pickupfault == 0 || task.pickupresetstep != 0)
                    throw new InvalidOperationException("当前任务未处于等待人工恢复状态");

                if (task.pickupfault == 1 && !rescan)
                {
                    correctedCode = correctedCode?.Trim();
                    if (string.IsNullOrEmpty(correctedCode) || correctedCode != task.pickuprgvcode || correctedCode != task.palletno)
                        throw new ArgumentException("更正的 TCP 托盘号必须与实物核对后的 RGV 托盘号及任务托盘号一致");
                }
                else correctedCode = null;
                task.pickupcorrectedcode = correctedCode;
                task.pickupresetstep = 1;
                task.lasterror = "等待 PLC 和 RGV 复位";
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
                        // 接货异常已经落库，先发去安全位置的命令值 1，再置 RGV 异常标志 2。
                        await Rgv.ReportPickupFaultAsync(task.rgvno, vehicleTask, token);
                        task.avoidanceposition = 1;
                        task.pickupresetstep = -2;
                        break;
                    case -2:
                        // 异常状态由 WCS 写 1 并保持到人工复位。
                        await WriteIntAsync(WriteDb(), PickupPlcFaultOffset(task.rgvno), 1, token);
                        task.pickupresetstep = 0;
                        task.lasterror = "等待人工核对托盘并复位";
                        break;
                    case 1:
                        RgvSnapshot parked = await Rgv.RefreshAsync(task.rgvno, token);
                        if (!parked.IsFresh || !parked.Connected || parked.Status is not { RunState: 0, GoodsState: 2 } stopped
                            || stopped.TaskNo != task.id)
                            throw new InvalidOperationException("等待原车载任务停稳后再复位");
                        // 该点位由 WCS 持有，无 PLC 清零握手。
                        await WriteIntAsync(WriteDb(), PickupPlcFaultOffset(task.rgvno), 0, token);
                        task.pickupresetstep = 2;
                        break;
                    case 2:
                        // 复位回到接货核验后才重新触发相机，人工已更正时使用任务表里的更正值。
                        await Rgv.RequestPickupResetAsync(task.rgvno, vehicleTask, token);
                        task.pickupresetstep = 3;
                        break;
                    case 3:
                        RgvSnapshot snapshot = await Rgv.RefreshAsync(task.rgvno, token);
                        if (!snapshot.IsFresh || !snapshot.Connected || snapshot.Command?.Response is not (0 or 1)
                            || snapshot.Status is not { Alarm: 0, RunState: 0, GoodsState: 2 } current
                            || current.TaskNo != task.id || snapshot.Feedback?.DeliverRequest != 1)
                            throw new InvalidOperationException("等待 PLC 和 RGV 复位完成并恢复本任务送货申请");
                        task.pickupfault = 0;
                        task.pickupresetstep = 0;
                        task.status = 2;
                        break;
                }
            }, token);
        }

        private int PickupPlcFaultOffset(string vehicle)
            => DestackerGroupProfile.RgvFaultOffset(Profile.RgvIndex(vehicle));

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

        private async Task<bool> OutTargetReadyAsync(TaskInfo task, CancellationToken token)
        {
            if (task.boxcount > 0) return await PickReadyAsync(task.targetstation, token);
            StackerState state = await BusinessIo(task.targetstation, 3).ReadStackAsync(token);
            return state.InAllowed && !state.InDone && !state.RequestOut && state.RequestFlag == 0;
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
            string palletNo = S7Codec.ReadPalletNo(pallet, 0);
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
            S7Codec.WriteInt16(payload, 54, scanRequired ? (short)1 : (short)0);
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
