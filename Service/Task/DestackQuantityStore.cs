using Interface.Logs;
using Model.Entities;
using Model.Logs;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>
    /// 国外模式拆垛数量台账读写。所有操作串行化，避免扫码累加与拆垛完成写入互相覆盖。
    /// 每次数量变化写一条「拆垛台账」日志，便于追溯是哪一步把数量抬高。
    /// </summary>
    public static class DestackQuantityStore
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        /// <summary>台账数量变更日志出口，应用启动时注入 ILogService。</summary>
        public static ILogService? Logger { get; set; }

        private static void LogChange(string palletNo, string content, string detail)
            => Logger?.WriteSystem(LogRiskLevel.Low, "拆垛台账", "数量变更", content, detail, palletNo);

        /// <summary>扫码器每复核一箱，累加对应托盘的已复核数量；没有台账或托盘进入新一轮拆垛时新建行。</summary>
        public static async Task IncrementScannedAsync(ISqlSugarClient db, string palletNo, int stationNo,
            long taskId, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return;
            await Gate.WaitAsync(token);
            try
            {
                DestackQuantityRecord? row = await GetAsync(db, palletNo);
                // 托盘是循环使用的实物：上一轮任务已结束时保留旧行供追溯，新一轮另建台账，
                // 避免沿用它“上报完成”的回执和已扫数量，导致新托盘提前结单。
                if (row == null || !await IsSameCycleAsync(db, row, taskId))
                {
                    await db.Insertable(new DestackQuantityRecord
                    {
                        palletno = palletNo,
                        stationno = stationNo,
                        taskid = taskId,
                        plcdestackedquantity = 0,
                        scannedquantity = 1
                    }).ExecuteCommandAsync();
                    LogChange(palletNo, row == null
                            ? "托盘 " + palletNo + " 新建台账，已扫 0→1"
                            : "托盘 " + palletNo + " 新一轮拆垛新建台账，已扫 0→1",
                        "原因=扫码+1；工位=" + stationNo + "；任务=" + taskId
                        + (row == null ? "" : "；上一轮任务=" + row.taskid));
                    return;
                }

                int previousScanned = row.scannedquantity;
                await db.Updateable<DestackQuantityRecord>()
                    .SetColumns(x => x.scannedquantity == x.scannedquantity + 1)
                    .SetColumns(x => x.stationno == stationNo)
                    .SetColumns(x => x.taskid == taskId)
                    .SetColumns(x => x.updatetime == DateTime.Now)
                    .Where(x => x.id == row.id)
                    .ExecuteCommandAsync();
                LogChange(palletNo, "托盘 " + palletNo + " 已扫 " + previousScanned + "→" + (previousScanned + 1),
                    "原因=扫码+1；工位=" + stationNo + "；任务=" + taskId);
                // 漏扫补录后已扫数量追平 PLC 已拆数量时解除锁定，任务可继续核验。
                await TryUnlockCoreAsync(db, palletNo);
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>
        /// 台账行与本次任务是否属于同一轮拆垛：
        /// 入盘任务 → 拆垛检验任务是同一托盘内的正常交接（检验任务的 parenttaskid 指向入盘任务），
        /// 两个方向都视为同一轮；其他任务号变化说明托盘已开始新一轮使用。
        /// </summary>
        private static async Task<bool> IsSameCycleAsync(ISqlSugarClient db, DestackQuantityRecord row, long taskId)
        {
            if (taskId <= 0 || row.taskid == taskId) return true;
            if (row.taskid <= 0) return false;
            TaskInfo? current = await db.Queryable<TaskInfo>().InSingleAsync(taskId);
            if (current != null && current.parenttaskid == row.taskid) return true;
            // 反向兼容：台账已绑定拆垛检验任务，本次上报仍来自其父入盘任务（迁移前的在途记录）。
            TaskInfo? bound = await db.Queryable<TaskInfo>().InSingleAsync(row.taskid);
            return bound != null && bound.parenttaskid == taskId;
        }

        /// <summary>拆垛完成发现漏扫时锁定当前周期台账，后续扫码不再绑定该托盘。</summary>
        public static async Task LockMissingScanAsync(ISqlSugarClient db, string palletNo, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return;
            await Gate.WaitAsync(token);
            try
            {
                DestackQuantityRecord? row = await GetAsync(db, palletNo);
                if (row == null) return;
                await db.Updateable<DestackQuantityRecord>()
                    .SetColumns(x => x.scanlocked == 1)
                    .SetColumns(x => x.scanstatus == "漏扫待补录")
                    .SetColumns(x => x.updatetime == DateTime.Now)
                    .Where(x => x.id == row.id)
                    .ExecuteCommandAsync();
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>已扫数量追平 PLC 已拆数量后解除漏扫锁定。</summary>
        private static async Task TryUnlockCoreAsync(ISqlSugarClient db, string palletNo)
        {
            DestackQuantityRecord? row = await GetAsync(db, palletNo);
            if (row == null || row.scanlocked == 0) return;
            int target = row.plcdestackedquantity > 0 ? row.plcdestackedquantity : row.planquantity;
            if (target <= 0 || row.scannedquantity < target) return;
            await db.Updateable<DestackQuantityRecord>()
                .SetColumns(x => x.scanlocked == 0)
                .SetColumns(x => x.scanstatus == "正常")
                .SetColumns(x => x.updatetime == DateTime.Now)
                .Where(x => x.id == row.id)
                .ExecuteCommandAsync();
            LogChange(palletNo, "托盘 " + palletNo + " 解除漏扫锁定",
                "已扫=" + row.scannedquantity + "；目标=" + target);
        }

        /// <summary>
        /// 人工删除失败扫码记录后回退已扫数量；已扫数低于目标时解除漏扫锁定，
        /// 让现场可以重新扫码上传。WMS 已确认数量不回退，避免影响已成功上传的箱数。
        /// </summary>
        public static async Task DecrementScannedAsync(ISqlSugarClient db, string palletNo,
            CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return;
            await Gate.WaitAsync(token);
            try
            {
                DestackQuantityRecord? row = await GetAsync(db, palletNo);
                if (row == null || row.scannedquantity <= 0) return;
                int oldScanned = row.scannedquantity;
                int newScanned = oldScanned - 1;
                await db.Updateable<DestackQuantityRecord>()
                    .SetColumns(x => x.scannedquantity == newScanned)
                    .SetColumns(x => x.updatetime == DateTime.Now)
                    .Where(x => x.id == row.id)
                    .ExecuteCommandAsync();
                LogChange(palletNo, "删除失败扫码记录，已扫 " + oldScanned + "→" + newScanned,
                    "失败记录不计入 WMS 成功数量，删除后允许重新扫码上传");
                int target = row.plcdestackedquantity > 0 ? row.plcdestackedquantity : row.planquantity;
                if (row.scanlocked == 1 && row.wmsreportsuccess == 0
                    && (target <= 0 || newScanned < target))
                {
                    await db.Updateable<DestackQuantityRecord>()
                        .SetColumns(x => x.scanlocked == 0)
                        .SetColumns(x => x.scanstatus == "正常")
                        .SetColumns(x => x.updatetime == DateTime.Now)
                        .Where(x => x.id == row.id)
                        .ExecuteCommandAsync();
                    LogChange(palletNo, "托盘 " + palletNo + " 解除漏扫锁定",
                        "删除失败记录后已扫=" + newScanned + "；目标=" + target);
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>
        /// 拆垛完成时写入 WMS 计划数量和 PLC 已拆垛数量，并把已复核数量补到当前实际扫描数。
        /// PLC 数量为 0 时保留台账里最后一次非 0 的已拆垛数量。
        /// </summary>
        public static async Task<DestackQuantityRecord> SetPlcQuantityAsync(ISqlSugarClient db, string palletNo,
            int stationNo, long taskId, int plcDestackedQuantity, int planQuantity, int scannedQuantity,
            CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(palletNo))
                throw new ArgumentException("托盘号不能为空", nameof(palletNo));

            await Gate.WaitAsync(token);
            try
            {
                DestackQuantityRecord? row = await GetAsync(db, palletNo);
                // 同一托盘换新任务时保留上一轮台账，另建本轮记录，避免沿用旧回执提前判定完成。
                bool newCycle = row != null && !await IsSameCycleAsync(db, row, taskId);
                if (row == null || newCycle)
                {
                    row = new DestackQuantityRecord
                    {
                        palletno = palletNo,
                        stationno = stationNo,
                        taskid = taskId,
                        planquantity = planQuantity,
                        plcdestackedquantity = plcDestackedQuantity,
                        scannedquantity = scannedQuantity
                    };
                    row.id = await db.Insertable(row).ExecuteReturnBigIdentityAsync();
                    LogChange(palletNo, newCycle
                            ? "托盘 " + palletNo + " 新一轮拆垛新建台账"
                            : "托盘 " + palletNo + " 新建台账",
                        "计划=" + planQuantity + "；已拆=" + plcDestackedQuantity + "；已扫=" + scannedQuantity
                        + "；原因=拆垛核对首次写入；任务=" + taskId);
                    return row;
                }

                int oldPlan = row.planquantity;
                int oldPlc = row.plcdestackedquantity;
                int oldScanned = row.scannedquantity;
                row.planquantity = planQuantity;
                if (plcDestackedQuantity > 0)
                    row.plcdestackedquantity = plcDestackedQuantity;
                row.scannedquantity = Math.Max(row.scannedquantity, scannedQuantity);
                if (oldPlan != row.planquantity || oldPlc != row.plcdestackedquantity || oldScanned != row.scannedquantity)
                    LogChange(palletNo, "托盘 " + palletNo + " 台账更新",
                        "计划 " + oldPlan + "→" + row.planquantity
                        + "；已拆 " + oldPlc + "→" + row.plcdestackedquantity
                        + "；已扫 " + oldScanned + "→" + row.scannedquantity
                        + "；本次入参 计划=" + planQuantity + " 已拆=" + plcDestackedQuantity + " 已扫=" + scannedQuantity
                        + "；原因=拆垛核对写入；任务=" + taskId);
                row.stationno = stationNo;
                row.taskid = taskId;
                // 计划数量补齐后，若已有 WMS 回执满足全部确认，同步标记上报完成，避免台账一直停留在未上报。
                if (row.planquantity > 0
                    && (row.wmsconfirmedquantity ?? 0) >= row.planquantity
                    && row.wmsremainingquantity == 0)
                    row.wmsreportsuccess = 1;
                row.updatetime = DateTime.Now;
                await db.Updateable(row).UpdateColumns(x => new
                {
                    x.planquantity,
                    x.plcdestackedquantity,
                    x.scannedquantity,
                    x.stationno,
                    x.taskid,
                    x.wmsreportsuccess,
                    x.updatetime
                }).Where(x => x.id == row.id).ExecuteCommandAsync();
                await TryUnlockCoreAsync(db, palletNo);
                return row;
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>按托盘号读取当前周期台账（最新一行）；历史行保留供追溯，没有记录返回 null。</summary>
        public static async Task<DestackQuantityRecord?> GetAsync(ISqlSugarClient db, string palletNo)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return null;
            return await db.Queryable<DestackQuantityRecord>()
                .Where(x => x.palletno == palletNo)
                .OrderBy(x => x.id, OrderByType.Desc)
                .FirstAsync();
        }

        /// <summary>WMS 数量上报成功：标记当前周期台账上报成功，历史行保留供追溯。</summary>
        public static async Task MarkWmsReportedAsync(ISqlSugarClient db, string palletNo, CancellationToken token,
            long? taskId = null)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return;
            await Gate.WaitAsync(token);
            try
            {
                DestackQuantityRecord? row = await GetAsync(db, palletNo);
                if (row == null) return;
                // 旧周期任务的迟到回执不能把新一轮台账标记为已上报。
                if (taskId is > 0 && !await IsSameCycleAsync(db, row, taskId.Value)) return;
                await db.Updateable<DestackQuantityRecord>()
                    .SetColumns(x => x.wmsreportsuccess == 1)
                    .SetColumns(x => x.updatetime == DateTime.Now)
                    .Where(x => x.id == row.id).ExecuteCommandAsync();
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>
        /// 记录逐箱上报返回的累计确认数量和剩余数量；
        /// 确认数量达到计划数量且剩余为 0 时标记全部上报完成。
        /// </summary>
        public static async Task UpdateWmsReceiptAsync(ISqlSugarClient db, string palletNo, int confirmedQuantity,
            int remainingQuantity, CancellationToken token, long? taskId = null)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return;
            await Gate.WaitAsync(token);
            try
            {
                DestackQuantityRecord? row = await GetAsync(db, palletNo);
                if (row == null) return;
                // 旧周期任务的迟到回执不能写到新一轮台账上，否则会提前判定上报完成。
                if (taskId is > 0 && !await IsSameCycleAsync(db, row, taskId.Value))
                {
                    LogChange(palletNo, "托盘 " + palletNo + " 忽略非当前周期WMS回执",
                        "台账任务=" + row.taskid + "；回执任务=" + taskId
                        + "；确认=" + confirmedQuantity + "；剩余=" + remainingQuantity);
                    return;
                }
                // 同一流水重试时 WMS 可能返回落后于当前进度的回执，确认数量只允许前进，不能被改小。
                int currentConfirmed = row.wmsconfirmedquantity ?? 0;
                int currentRemaining = row.wmsremainingquantity ?? int.MaxValue;
                if (confirmedQuantity < currentConfirmed
                    || confirmedQuantity == currentConfirmed && remainingQuantity > currentRemaining)
                {
                    LogChange(palletNo, "托盘 " + palletNo + " 忽略落后WMS回执",
                        "当前确认=" + currentConfirmed + " 剩余=" + currentRemaining
                        + "；回执确认=" + confirmedQuantity + " 剩余=" + remainingQuantity);
                    return;
                }
                int completed = remainingQuantity <= 0 && row.planquantity > 0
                    && confirmedQuantity >= row.planquantity ? 1 : 0;
                await db.Updateable<DestackQuantityRecord>()
                    .SetColumns(x => x.wmsconfirmedquantity == confirmedQuantity)
                    .SetColumns(x => x.wmsremainingquantity == remainingQuantity)
                    .SetColumns(x => x.wmsreportsuccess == completed)
                    .SetColumns(x => x.updatetime == DateTime.Now)
                    .Where(x => x.id == row.id).ExecuteCommandAsync();
                if (confirmedQuantity != currentConfirmed || row.wmsremainingquantity != remainingQuantity)
                    LogChange(palletNo, "托盘 " + palletNo + " WMS回执更新",
                        "确认 " + currentConfirmed + "→" + confirmedQuantity
                        + "；剩余 " + (row.wmsremainingquantity?.ToString() ?? "无") + "→" + remainingQuantity
                        + "；上报完成=" + completed);
                await TryUnlockCoreAsync(db, palletNo);
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>国内模式完成后清理台账。</summary>
        public static async Task DeleteAsync(ISqlSugarClient db, string palletNo)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return;
            await Gate.WaitAsync();
            try
            {
                await db.Deleteable<DestackQuantityRecord>()
                    .Where(x => x.palletno == palletNo).ExecuteCommandAsync();
            }
            finally
            {
                Gate.Release();
            }
        }
    }
}
