using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Model.Entities;
using Model.Logs;
using Model.PLC;
using Model.RGV;
using Model.Tasks;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>
    /// 本类负责轮询、任务存取和设备下发。
    /// 各组工位地址和业务入口在 Plc1Business～Plc4Business。
    /// 每组一条循环、一个数据库连接、一把锁，某组故障不阻塞其他组。
    /// </summary>
    public abstract class PlcBusinessBase : IDisposable
    {
        protected readonly IPlcService Plc;
        protected readonly IRgvService Rgv;
        protected readonly IWmsTaskClient Wms;
        protected readonly RgvTraffic Traffic;
        protected readonly ISqlSugarClient Db;
        private readonly ILogService _logs;
        protected readonly SemaphoreSlim TaskGate = new SemaphoreSlim(1, 1);
        private readonly List<DestackerStationIo> _stations = new List<DestackerStationIo>();
        private readonly Dictionary<int, DestackerProductRequestIo> _productRequests = new();
        private readonly Dictionary<int, DestackerProductWriter> _productWriters = new();
        private readonly Dictionary<int, TaskInfo> _unsavedTasks = new Dictionary<int, TaskInfo>();
        private readonly List<PlcBusinessIo> _outStations = new List<PlcBusinessIo>();
        private readonly List<PlcBusinessIo> _stackStations = new List<PlcBusinessIo>();
        private readonly Dictionary<int, (TaskInfo Request, Task<Exception?> Receipt)> _notifications = new();
        public int GroupNo { get; }
        public string PlcCode { get; }

        protected PlcBusinessBase(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic, int groupNo, string plcCode)
        {
            Db = db.CopyNew(); // 四组不能并发使用同一个数据库连接。
            _logs = logs;
            Plc = plc;
            Rgv = rgv;
            Wms = wms;
            Traffic = traffic;
            GroupNo = groupNo;
            PlcCode = plcCode;
        }

        /// <summary>登记 DB600 入盘状态区。</summary>
        protected void AddInboundRead(int stationNo, int offset)
        {
            _stations.Add(new DestackerStationIo(Plc, PlcCode, stationNo, offset));
        }

        /// <summary>登记 DB600 产品信息申请区。</summary>
        protected void AddProductRequestRead(int stationNo, int offset)
        {
            _productRequests.Add(stationNo, new DestackerProductRequestIo(Plc, PlcCode, offset));
        }

        protected DestackerProductRequestIo ProductRequest(int stationNo) => _productRequests[stationNo];

        /// <summary>登记 DB500。产品数据后紧跟 2 字节收到标志。</summary>
        protected void AddStationWrite(int stationNo, int productOffset, int payloadLength)
        {
            _productWriters.Add(stationNo, new DestackerProductWriter(Plc, PlcCode, productOffset, payloadLength));
        }

        protected DestackerProductWriter ProductWriter(int stationNo) => _productWriters[stationNo];

        protected void AddOutStation(int station, int offset)
        {
            _outStations.Add(new PlcBusinessIo(Plc, PlcCode, station, offset));
        }

        protected void AddStackStation(int station, int offset)
        {
            _stackStations.Add(new PlcBusinessIo(Plc, PlcCode, station, offset));
        }

        protected PlcBusinessIo BusinessIo(int station, int type)
        {
            List<PlcBusinessIo> list = _outStations;
            if (type == 3) list = _stackStations;
            PlcBusinessIo? io = null;
            foreach (PlcBusinessIo item in list)
            {
                if (item.StationNo == station)
                {
                    io = item;
                    break;
                }
            }
            if (io == null) throw new InvalidOperationException("本组无此出盘/叠盘工位：" + station);
            return io;
        }

        /// <summary>顺序执行本组一轮，再延时；不会出现Timer回调重叠执行同一组。</summary>
        public async Task RunAsync(int intervalMs, CancellationToken token)
        {
            try
            {
                while (token.IsCancellationRequested == false)
                {
                    await TickAsync(token);
                    await Task.Delay(intervalMs, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 正常停机，保留数据库中的当前步骤。
            }
        }

        public async Task<int> TickAsync(CancellationToken token)
        {
            await TaskGate.WaitAsync(token);
            int count = 0;
            try
            {
                // 先处理满叠盘组，再处理拆垛工位，避免先接单个空盘而没有车辆清满盘组。
                foreach (PlcBusinessIo io in _stackStations)
                {
                    try { await TickStackAsync(io, token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _logs.WritePlc(LogRiskLevel.Medium, "PLC/" + PlcCode, "Stack",
                            "叠盘工位" + io.StationNo + "：" + ex.Message, success: false);
                    }
                }
                foreach (DestackerStationIo io in _stations)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await TickStationAsync(io, token);
                        count++;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logs.WritePlc(LogRiskLevel.Medium, "PLC/" + PlcCode, "Business",
                            "工位" + io.StationNo + "：" + ex.Message, success: false);
                    }
                }
                return count;
            }
            finally
            {
                TaskGate.Release();
            }
        }

        protected abstract Task TickStationAsync(DestackerStationIo io, CancellationToken token);

        protected abstract Task TickStackAsync(PlcBusinessIo io, CancellationToken token);

        protected void ReportAlarm(TaskInfo task, string message)
        {
            _logs.WritePlc(LogRiskLevel.High, "PLC/" + PlcCode, "PalletFlow", message, target: task.palletno, success: false);
        }

        /// <summary>记录一次由输送线 PLC 申请触发的新业务建单，便于按 PLC 分类追溯设备动作来源。</summary>
        protected void WritePlcTrigger(string operation, int stationNo, string palletNo)
        {
            _logs.WritePlc(LogRiskLevel.Low, "PLC/" + PlcCode, "PlcTrigger",
                operation + "：工位 " + stationNo + "，托盘 " + palletNo, target: palletNo);
        }

        /// <summary>记录 RGV 接货扫码核验结果：DB22 码、相机 TCP 码与任务托盘号一并留痕，成功失败都记。</summary>
        protected void WritePickupScanLog(TaskInfo task, string? rgvCode, string? tcpCode, string message, bool success)
        {
            string detail = "任务托盘号=" + task.palletno + "；DB22托盘码=" + (rgvCode ?? "")
                + "；相机TCP托盘码=" + (tcpCode ?? "");
            _logs.WriteRgv(success ? LogRiskLevel.Low : LogRiskLevel.High, "RGV/" + task.rgvno,
                "接货核验", message, detail: detail, target: task.palletno, success: success);
        }

        /// <summary>DB22 托盘码为空、临时以相机码通过核验时的警告记录。</summary>
        protected void WritePickupScanWarning(TaskInfo task, string? tcpCode, string message)
        {
            string detail = "任务托盘号=" + task.palletno + "；DB22托盘码=；相机TCP托盘码=" + (tcpCode ?? "");
            _logs.WriteRgv(LogRiskLevel.High, "RGV/" + task.rgvno, "接货核验", message,
                detail: detail, target: task.palletno, success: true);
        }

        protected abstract bool SupportsFlowVersion(int version);

        protected async Task<bool> FlushPendingAsync(int station)
        {
            if (!_unsavedTasks.TryGetValue(station, out TaskInfo? pending)) return false;
            await SaveAsync(pending);
            _unsavedTasks.Remove(station);
            return true;
        }

        protected async Task AdvanceTaskAsync(TaskInfo task, Func<Task> advance, CancellationToken token)
        {
            int oldStep = task.flowstep;
            int oldStatus = task.status;
            string oldError = task.lasterror;
            task.lasterror = "";
            _unsavedTasks[task.stationno] = task;
            try
            {
                await advance();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (FollowUpPersistenceException)
            {
                // 本次事务可能已经提交。下轮从数据库读取搬运与后续记录，避免覆盖提交结果。
                _unsavedTasks.Remove(task.stationno);
                throw;
            }
            catch (Exception ex)
            {
                task.lasterror = ex.Message;
                if (task.status != 10 && !ex.Message.StartsWith("等待", StringComparison.Ordinal))
                    task.status = 6;
            }
            await SaveAsync(task);
            _unsavedTasks.Remove(task.stationno);
            WritePalletFlowLog(task, oldStep, oldStatus);
            if (task.lasterror != "" && task.lasterror != oldError)
                _logs.WritePlc(LogRiskLevel.Medium, "PLC/" + PlcCode, "Wait", task.lasterror, success: false);
        }

        /// <summary>本次搬运结单与后续 PLC 作业建单使用同一个事务。</summary>
        protected async Task CompleteWithFollowUpAsync(TaskInfo completed, TaskInfo followUp)
        {
            DateTime now = DateTime.Now;
            try
            {
                Db.Ado.BeginTran();
                await Db.Insertable(followUp).ExecuteCommandAsync();
                int updated = await Db.Updateable<TaskInfo>()
                    .SetColumns(x => x.flowstep == 100)
                    .SetColumns(x => x.status == 8)
                    .SetColumns(x => x.vehicleassigned == false)
                    .SetColumns(x => x.lasterror == "")
                    .SetColumns(x => x.updatetime == now)
                    .Where(x => x.id == completed.id && x.flowstep == completed.flowstep && x.status == completed.status)
                    .ExecuteCommandAsync();
                if (updated != 1) throw new InvalidOperationException("待结单的搬运任务已变化");
                Db.Ado.CommitTran();
            }
            catch (Exception error)
            {
                Db.Ado.RollbackTran();
                throw new FollowUpPersistenceException("等待保存搬运完成和对应的 PLC 作业记录", error);
            }

            completed.flowstep = 100;
            completed.status = 8;
            completed.vehicleassigned = false;
            completed.lasterror = "";
            completed.updatetime = now;
        }

        private sealed class FollowUpPersistenceException(string message, Exception innerException)
            : IOException(message, innerException);

        /// <summary>读取空盘组任务的15个托盘清单；槽位必须从1到15连续。</summary>
        protected async Task<string[]> StackPalletsAsync(TaskInfo task)
        {
            List<TaskPalletRecord> rows = await Db.Queryable<TaskPalletRecord>()
                .Where(x => x.TaskId == task.id).OrderBy(x => x.Slot).ToListAsync();
            if (rows.Count != 15) throw new InvalidOperationException("空盘组原始15槽清单不完整");
            string[] pallets = new string[15];
            for (int i = 0; i < 15; i++)
            {
                if (rows[i].Slot != i + 1) throw new InvalidOperationException("空盘组托盘槽位不连续");
                pallets[i] = rows[i].PalletNo;
            }
            return pallets;
        }

        /// <summary>PLC 已确认交接的回库单继续等 WMS，设备轮询仍可接下一条申请。</summary>
        protected async Task TickNotificationAsync(int station, CancellationToken token)
        {
            if (_notifications.TryGetValue(station, out var pending))
            {
                if (!pending.Receipt.IsCompleted) return;

                Exception? error = await pending.Receipt;
                TaskInfo? current = await Db.Queryable<TaskInfo>().InSingleAsync(pending.Request.id);
                _notifications.Remove(station);
                if (current == null || current.flowstep != 9 || current.status is 8 or 9 or 10) return;

                current.vehicleassigned = false;
                current.wmsoutboundtaskid = pending.Request.wmsoutboundtaskid;
                current.wmsunit = pending.Request.wmsunit;
                current.wmsinboundport = pending.Request.wmsinboundport;
                current.wmsinboundtaskid = pending.Request.wmsinboundtaskid;
                await AdvanceTaskAsync(current, () =>
                {
                    if (error is OperationCanceledException)
                    {
                        current.lasterror = "等待 WMS 回库回执，沿用原请求流水";
                        return Task.CompletedTask;
                    }
                    if (error != null) throw error;
                    if (current.businesstype == 3)
                    {
                        // 流程四第6步：空盘组入库回执成功后，还要等该拣选口实际恢复空闲才结单。
                        current.flowstep = 10;
                        current.status = 2;
                    }
                    else
                    {
                        // 流程三：零拆回库在 WMS 回执后即可结单。
                        current.flowstep = 100;
                        current.status = 8;
                    }
                    return Task.CompletedTask;
                }, token);
                return;
            }

            List<TaskInfo> awaitingReceipts = await Db.Queryable<TaskInfo>().Where(x => x.groupno == GroupNo && x.stationno == station
                    && (x.businesstype == 2 || x.businesstype == 3) && x.flowstep == 9
                    && x.status != 6 && x.status != 8 && x.status != 9 && x.status != 10)
                .OrderBy(x => x.updatetime).OrderBy(x => x.id).ToListAsync();
            TaskInfo? task = null;
            foreach (TaskInfo item in awaitingReceipts)
            {
                if (SupportsFlowVersion(item.flowversion))
                {
                    task = item;
                    break;
                }
            }
            if (task == null) return;

            try
            {
                string[]? pallets = task.businesstype == 3 ? await StackPalletsAsync(task) : null;
                _notifications.Add(station, (task, NotifyWmsAsync(task, pallets, token)));
            }
            catch (InvalidOperationException error)
            {
                _notifications.Add(station, (task, Task.FromResult<Exception?>(error)));
            }
        }

        private async Task<Exception?> NotifyWmsAsync(TaskInfo task, string[]? pallets, CancellationToken token)
        {
            try
            {
                if (pallets != null) await Wms.NotifyStackInboundAsync(task, pallets, token);
                else if (task.wholepallet == 2 && task.boxcount > 0) await Wms.NotifyReturnAsync(task, token);
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        }

        /// <summary>同一辆车只承接一个已发布或下发结果待确认的任务。</summary>
        protected async Task<bool> CanUseRgvAsync(TaskInfo task)
        {
            bool occupied = await Db.Queryable<TaskInfo>().Where(x => x.rgvno == task.rgvno && x.id != task.id
                && x.status != 8 && x.status != 9 && x.source != "PLC产品申请"
                && x.businesstype != PlcTaskBusiness.DestackInspection && x.businesstype != PlcTaskBusiness.ArrivalProduct
                && (x.status == 10 || x.vehicleassigned && (x.businesstype == 1 || x.flowstep != 9))).AnyAsync();
            if (occupied) task.lasterror = "等待本侧RGV处理上一工位任务";
            return occupied == false;
        }

        /// <summary>
        /// 发车前将状态10落库，成功才进入下一步。断电或通信中断时保留待核对，
        /// 防止“设备已经收到，程序却不知道”时再次发车。这里不循环重发。
        /// </summary>
        protected async Task SendRgvAsync(TaskInfo task, int destination, bool delivery, int nextStep, CancellationToken token, bool resend = false)
        {
            if (Plc.IsConnected(task.rgvno) == false)
            {
                task.lasterror = "等待" + task.rgvno + "连接";
                return;
            }
            RgvDispatchRequest request = new RgvDispatchRequest();
            request.TaskNo = checked((int)task.id);
            // 一次只下发一个阶段：接货只填接货地，送货只填送货地。
            if (delivery) request.DeliverStation = destination;
            else request.ReceiveStation = task.pickupstation;
            request.IsDelivery = delivery;
            request.IsResend = resend;
            bool wasAssigned = task.vehicleassigned;
            task.vehicleassigned = true;
            if (resend) task.resendhandled = true;
            try { await MarkSendingAsync(task, nextStep); }
            catch
            {
                task.vehicleassigned = wasAssigned;
                if (resend) task.resendhandled = false;
                throw;
            }
            RgvDispatchResult result = await Rgv.DispatchAsync(task.rgvno, request, token);
            if (result.Success)
            {
                task.flowstep = nextStep;
                task.pendingnextstep = 0;
                task.status = 2;
                task.lasterror = "";
            }
            else
            {
                task.lasterror = result.Message;
                if (result.CommunicationFailure == false)
                {
                    task.status = 2;
                    task.vehicleassigned = wasAssigned;
                    task.pendingnextstep = 0;
                    if (resend) task.resendhandled = false;
                }
            }
        }

        /// <summary>只响应当前任务的 DB22.DBB14 申请。同一次置 1 最多重发一次。</summary>
        protected async Task<bool> HandleRgvResendAsync(TaskInfo task, bool waitingPickup, bool waitingDelivery, CancellationToken token)
        {
            if (!task.vehicleassigned) return false;
            if (!waitingPickup && !waitingDelivery) return false;

            RgvSnapshot rgv = await Rgv.RefreshAsync(task.rgvno, token);
            if (!rgv.Connected || !rgv.IsFresh || rgv.Feedback == null)
                throw new InvalidOperationException("等待 " + task.rgvno + " 刷新避让申请状态");
            if (rgv.Feedback.ResendRequest == 0)
            {
                task.resendhandled = false;
                return false;
            }
            if (rgv.Status?.TaskNo != task.id)
                throw new InvalidOperationException("等待核对 " + task.rgvno + " 的避让申请任务号");
            if (task.resendhandled)
                throw new InvalidOperationException("等待RGV清除已响应的避让重发申请");

            // 松开接货阶段后才核对条码。已载货且尚未发送送货指令时，不重发接货动作。
            if (waitingPickup && rgv.Status.GoodsState == 2)
                throw new InvalidOperationException("等待RGV清除接货阶段的避让重发申请");
            if (waitingDelivery && rgv.Status.GoodsState == 1) return false;
            int destination = task.flowstep == 52 ? task.exceptionstation : task.targetstation;
            await SendRgvAsync(task, destination, waitingDelivery, task.flowstep, token, resend: true);
            return true;
        }

        /// <summary>收到标志同样先落库为待核对；业务数据已写入且读回一致才允许调用。</summary>
        protected async Task PublishAsync(TaskInfo task, DestackerProductWriter writer, int nextStep, CancellationToken token)
        {
            if (task.plcdata == null) throw new InvalidOperationException("任务缺少拆垛业务字节");
            await writer.VerifyPayloadAsync(task.plcdata, token);
            await MarkSendingAsync(task, nextStep);
            await writer.PublishAsync(token);
            task.flowstep = nextStep;
            task.pendingnextstep = 0;
            task.status = 2;
            task.lasterror = "";
        }

        protected async Task MarkSendingAsync(TaskInfo task, int nextStep)
        {
            task.pendingnextstep = nextStep;
            task.status = 10;
            task.lasterror = "动作结果待核对，禁止重复下发";
            try
            {
                await SaveAsync(task);
            }
            catch
            {
                task.pendingnextstep = 0;
                task.status = 2; // 存库失败，还没有调用设备，可安全留在原步骤。
                throw;
            }
        }

        protected async Task SaveAsync(TaskInfo task)
        {
            task.updatetime = DateTime.Now;
            if (task.businesstype != 3 || task.inboundtime == null)
            {
                await Db.Updateable(task).ExecuteCommandAsync();
                return;
            }
            // 实际入库时间和整组托盘记录同一事务更新；DB失败时下轮只补存，不重复送货。
            Db.Ado.BeginTran();
            try
            {
                await Db.Updateable(task).ExecuteCommandAsync();
                DateTime time = task.inboundtime.Value;
                await Db.Updateable<TaskPalletRecord>().SetColumns(x => x.InboundTime == time)
                    .Where(x => x.TaskId == task.id && x.PalletNo != "").ExecuteCommandAsync();
                Db.Ado.CommitTran();
            }
            catch
            {
                Db.Ado.RollbackTran();
                throw;
            }
        }

        protected const int EmptyPalletConfirmed = 2;
        private const string ZeroRemainderAlarm = "零拆完成但余箱数为 0";

        protected static void RequirePartialRemainder(TaskInfo task, int remainingBoxes)
        {
            if (task.wholepallet != 2 || remainingBoxes > 0) return;
            if (remainingBoxes == 0)
            {
                if (task.zeroremainderstate == EmptyPalletConfirmed) return;
                task.zeroremainderstate = 1;
            }
            throw new InvalidOperationException($"零拆完成但余箱数为 {remainingBoxes}，请核对 PLC 和托盘");
        }

        /// <summary>人工恢复零拆余箱报警时，保存同一任务的空托确认。</summary>
        public async Task<bool> SetPausedAsync(long id, bool paused)
        {
            await TaskGate.WaitAsync();
            try
            {
                TaskInfo? task = await FindTaskAsync(id);
                if (task == null || task.status == 8 || task.status == 9 || task.status == 10) return false;
                if (paused == false && (task.status != 6 || task.pickupfault != 0)) return false;
                int oldStep = task.flowstep;
                int oldStatus = task.status;
                task.status = 2;
                if (paused) task.status = 6;
                else if (task.zeroremainderstate == 1 || task.wholepallet == 2
                    && task.lasterror.StartsWith(ZeroRemainderAlarm, StringComparison.Ordinal))
                {
                    task.zeroremainderstate = EmptyPalletConfirmed;
                    task.lasterror = "";
                }
                await SaveAsync(task);
                WritePalletFlowLog(task, oldStep, oldStatus);
                return true;
            }
            finally { TaskGate.Release(); }
        }

        /// <summary>只核对下发结果，不允许任意跳步。未执行留在原步骤，已执行进入对应等待步骤。</summary>
        public async Task<bool> ResolveAsync(long id, bool accepted)
        {
            await TaskGate.WaitAsync();
            try
            {
                TaskInfo? task = await FindTaskAsync(id);
                if (task == null || task.status != 10 || !SupportsFlowVersion(task.flowversion)) return false;
                int oldStep = task.flowstep;
                int oldStatus = task.status;
                int nextStep = task.pendingnextstep;
                if (nextStep == 0) return false;
                task.pendingnextstep = 0;
                if (!accepted) task.resendhandled = false;
                if (accepted) task.flowstep = nextStep;
                task.status = 2;
                task.lasterror = "";
                await SaveAsync(task);
                WritePalletFlowLog(task, oldStep, oldStatus);
                _logs.WritePlc(LogRiskLevel.Medium, "PLC/" + PlcCode, "Resolve",
                    "任务" + task.taskno + "人工确认已执行=" + accepted + "，继续步骤" + task.flowstep);
                return true;
            }
            finally { TaskGate.Release(); }
        }

        /// <summary>只在任务步骤或状态变化时记录托盘路线，避免每轮轮询都重复写日志。</summary>
        private void WritePalletFlowLog(TaskInfo task, int oldStep, int oldStatus)
        {
            if (string.IsNullOrWhiteSpace(task.palletno)) return;
            if (oldStep == task.flowstep && oldStatus == task.status) return;
            if (task.businesstype == PlcTaskBusiness.ArrivalProduct || task.source == "PLC产品申请") return;

            if (task.businesstype == PlcTaskBusiness.DestackInspection)
            {
                bool completed = task.status == 8;
                _logs.WritePlc(completed ? LogRiskLevel.Low : LogRiskLevel.Medium, "PLC/" + PlcCode, "DestackInspection",
                    $"工位 {task.stationno} 托盘 {task.palletno} 检验步骤 {oldStep} → {task.flowstep}，状态 {oldStatus} → {task.status}",
                    target: task.palletno, success: task.status is not (6 or 9 or 10));
                return;
            }

            string businessName = "入盘业务";
            if (task.businesstype == 2) businessName = "拆垛出盘";
            if (task.businesstype == 3) businessName = "空盘组入库";

            int fromStation = task.stationno;
            int toStation = task.targetstation;
            if (task.businesstype == 1)
            {
                fromStation = task.pickupstation;
                toStation = task.stationno;
                if (task.flowstep == 51 || task.flowstep == 52 || task.flowstep == 101)
                    toStation = task.exceptionstation;
            }

            string route = "路线待分配";
            if (fromStation > 0 && toStation > 0)
                route = fromStation + " → " + toStation;
            else if (fromStation > 0)
                route = fromStation + " → 目标待分配";

            string step = oldStep + " → " + task.flowstep;
            if (oldStep == task.flowstep) step = oldStep.ToString();

            string content = "托盘 " + task.palletno + "，" + businessName + "，路线 " + route
                + "，步骤 " + step + "，任务状态 " + oldStatus + " → " + task.status;
            LogRiskLevel riskLevel = LogRiskLevel.Low;
            bool success = true;
            if (task.status == 6 || task.status == 9 || task.status == 10)
            {
                riskLevel = LogRiskLevel.High;
                success = false;
                content = content + "，需要人工处理";
                if (string.IsNullOrWhiteSpace(task.lasterror) == false)
                    content = content + "：" + task.lasterror;
            }
            else if (task.status == 8)
            {
                content = content + "，已完成";
            }

            _logs.WritePlc(riskLevel, "PLC/" + PlcCode, "PalletFlow", content,
                target: task.palletno, success: success);
        }

        protected async Task<TaskInfo?> FindTaskAsync(long id)
        {
            TaskInfo? row = await Db.Queryable<TaskInfo>().FirstAsync(x => x.id == id && x.groupno == GroupNo);
            if (row == null || row.flowversion < 2) return null;
            TaskInfo? cached;
            if (_unsavedTasks.TryGetValue(row.stationno, out cached))
            {
                await SaveAsync(cached);
                _unsavedTasks.Remove(row.stationno);
                return cached.id == row.id ? cached : row;
            }
            return row;
        }

        public void Dispose()
        {
            Db.Dispose();
            TaskGate.Dispose();
        }
    }
}
