using Interface.Scheduling;
using Interface.PLC;
using Microsoft.AspNetCore.Mvc;
using Model.Entities;
using Model.Logs;
using Model.Tasks;
using Service.Tasks;
using SqlSugar;

namespace SJZ_WCS.Controllers
{
    /// <summary>
    /// 拆垛任务查询/干预接口（前端任务调度页面用）。
    /// <para>任务由后台服务 TaskSchedulingBackgroundService 自动推进，这里只做查询和人工暂停/恢复。</para>
    /// </summary>
    [ApiController]
    [Route("api/task")]
    public class TaskController : ControllerBase
    {
        private readonly ISqlSugarClient _db;
        private readonly ITaskSchedulingService _taskSchedulingService;
        private readonly IRgvService _rgv;

        /// <summary>
        /// 构造任务控制器。
        /// </summary>
        /// <param name="db">SqlSugar 客户端（分页查询任务）</param>
        /// <param name="taskSchedulingService">任务调度服务（人工暂停/恢复）</param>
        /// <param name="rgv">RGV 服务（重发复位）</param>
        public TaskController(ISqlSugarClient db, ITaskSchedulingService taskSchedulingService, IRgvService rgv)
        {
            _db = db;
            _taskSchedulingService = taskSchedulingService;
            _rgv = rgv;
        }

        /// <summary>
        /// 分页查询任务（过滤条件都可空）。
        /// </summary>
        /// <param name="status">任务状态：0新建 1等工位 2等RGV 3拆垛中 4回叠盘机 5等拣选口 6暂停 7回出口 8完成 9异常</param>
        /// <param name="groupno">任务组：1~4</param>
        /// <param name="keyword">任务号或托盘号（模糊匹配）</param>
        /// <param name="from">创建时间起（含）</param>
        /// <param name="to">创建时间止（含）</param>
        /// <param name="page">页码，从 1 开始</param>
        /// <param name="size">每页条数，1~100，默认 20</param>
        /// <param name="all">true 时返回全部匹配任务，忽略分页（任务调度页按托盘分组需要完整数据）</param>
        [HttpGet]
        public ActionResult GetPage([FromQuery] int? status = null, [FromQuery] int? groupno = null,
            [FromQuery] string? keyword = null, [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
            [FromQuery] int page = 1, [FromQuery] int size = 20,
            [FromQuery] bool activeOnly = false, [FromQuery] bool all = false)
        {
            if (page < 1)
            {
                return BadRequest("page 必须大于等于 1");
            }

            if (!all && (size < 1 || size > 100))
            {
                return BadRequest("size 取值范围 1~100");
            }

            ISugarQueryable<TaskInfo> query = _db.Queryable<TaskInfo>();
            if (activeOnly)
            {
                query = query.Where(x => x.status != 8);
            }

            if (status.HasValue)
            {
                query = query.Where(x => x.status == status.Value);
            }

            if (groupno.HasValue)
            {
                query = query.Where(x => x.groupno == groupno.Value);
            }

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                string key = keyword.Trim();
                query = query.Where(x => x.taskno.Contains(key) || x.palletno.Contains(key));
            }

            if (from.HasValue)
            {
                query = query.Where(x => x.createtime >= from.Value);
            }

            if (to.HasValue)
            {
                query = query.Where(x => x.createtime <= to.Value);
            }

            int total = query.Count();
            ISugarQueryable<TaskInfo> pageQuery = query.OrderByDescending(x => x.createtime);
            if (!all)
            {
                pageQuery = pageQuery.Skip((page - 1) * size);
                pageQuery = pageQuery.Take(size);
            }
            List<TaskInfo> items = pageQuery.ToList();

            // 拆盘任务列表带出该托盘的 WMS 已确认上传数量，供界面核对计划/已拆/已扫/上传。
            List<string> pallets = items.Where(x => x.businesstype == PlcTaskBusiness.DestackInspection
                && !string.IsNullOrWhiteSpace(x.palletno)).Select(x => x.palletno).Distinct().ToList();
            if (pallets.Count > 0)
            {
                Dictionary<string, int> uploaded = _db.Queryable<DestackQuantityRecord>()
                    .Where(x => pallets.Contains(x.palletno))
                    .OrderBy(x => x.id)
                    .ToList()
                    .GroupBy(x => x.palletno)
                    .ToDictionary(x => x.Key, x => x.Last().wmsconfirmedquantity ?? 0);
                foreach (TaskInfo item in items)
                {
                    if (uploaded.TryGetValue(item.palletno, out int quantity)) item.wmsuploadcount = quantity;
                }
            }

            return Ok(new
            {
                success = true,
                total,
                page,
                size,
                items
            });
        }

        /// <summary>按主键查询单条任务。</summary>
        /// <param name="id">任务主键</param>
        [HttpGet("{id:long}")]
        public ActionResult GetById(long id)
        {
            TaskInfo? task = _db.Queryable<TaskInfo>().First(x => x.id == id);
            if (task == null)
            {
                return NotFound("未找到任务：" + id);
            }

            return Ok(task);
        }

        /// <summary>任务关联的设备交互记录：RGV 指令下发与接货扫码核验明细。</summary>
        /// <param name="id">任务主键（即下发给 RGV 的车载任务号）</param>
        [HttpGet("{id:long}/trace")]
        public async Task<ActionResult> GetTrace(long id)
        {
            TaskInfo? task = await _db.Queryable<TaskInfo>().FirstAsync(x => x.id == id);
            if (task == null)
            {
                return NotFound("未找到任务：" + id);
            }

            // RGV 指令：模块 RGV/xxx，动作“任务下发”，内容形如“RGV任务 <id>，接货.../送货...”。
            // 兼容旧格式“任务号=<id>”，避免历史任务查不到下发记录。
            string keyword = "RGV任务 " + id + "，";
            string legacyKeyword = "任务号=" + id;
            List<SysLog> rgvLogs = await _db.Queryable<SysLog>()
                .Where(x => x.logcategory == LogCategory.Rgv && x.module.StartsWith("RGV/")
                    && (x.action == "任务下发" && x.content.Contains(keyword) || x.content.Contains(legacyKeyword)))
                .OrderBy(x => x.createdtime)
                .ToListAsync();
            // 接货扫码核验：按托盘号留痕，detail 内含 DB22 与相机 TCP 条码。
            List<SysLog> scanLogs = await _db.Queryable<SysLog>()
                .Where(x => x.logcategory == LogCategory.Rgv && x.action == "接货核验"
                    && x.target == task.palletno && x.createdtime >= task.createtime)
                .OrderBy(x => x.createdtime)
                .ToListAsync();
            // PLC 产品信息/产品申请写入记录：便于任务调度页核对标志位写入次数和内容。
            List<SysLog> plcLogs = await _db.Queryable<SysLog>()
                .Where(x => x.logcategory == LogCategory.Plc && x.target == task.palletno
                    && (x.action == "产品信息" || x.action == "产品申请"))
                .OrderBy(x => x.createdtime)
                .ToListAsync();

            return Ok(new { rgvLogs, scanLogs, plcLogs });
        }

        /// <summary>
        /// 人工强制结束任务：只把 WCS 任务置为完成，不向 RGV/PLC 下发任何指令。
        /// </summary>
        /// <param name="id">任务主键</param>
        /// <param name="request">强制结束原因（可空）</param>
        [HttpPost("{id:long}/finish")]
        public async Task<ActionResult> ForceFinish(long id, [FromBody] ForceFinishTaskRequest? request)
        {
            TaskInfo? task = await _db.Queryable<TaskInfo>().FirstAsync(x => x.id == id);
            if (task == null)
            {
                return NotFound("未找到任务：" + id);
            }

            if (task.status == 8)
            {
                return Conflict("任务已完成，无需重复结束：" + id);
            }

            string reason = "人工干预：" + (string.IsNullOrWhiteSpace(request?.Reason) ? "强制结束" : request.Reason.Trim());
            int updated = await _db.Updateable<TaskInfo>()
                .SetColumns(x => x.status == 8)
                .SetColumns(x => x.flowstep == 100)
                .SetColumns(x => x.pendingnextstep == 0)
                .SetColumns(x => x.vehicleassigned == false)
                .SetColumns(x => x.lasterror == reason)
                .SetColumns(x => x.updatetime == DateTime.Now)
                .Where(x => x.id == id && x.status != 8)
                .ExecuteCommandAsync();
            if (updated == 0)
            {
                return Conflict("任务状态已变化，请刷新后重试");
            }

            return Ok(new { success = true, id });
        }

        /// <summary>人工暂停任务（暂停后调度不再推进，可用恢复继续）。</summary>
        /// <param name="id">任务主键</param>
        [HttpPost("{id:long}/pause")]
        public async Task<ActionResult> Pause(long id)
        {
            bool result = await _taskSchedulingService.PauseAsync(id);
            if (!result)
            {
                return NotFound("未找到可暂停的任务：" + id);
            }

            return Ok(new { success = true, id });
        }

        /// <summary>人工恢复任务。</summary>
        /// <param name="id">任务主键</param>
        [HttpPost("{id:long}/resume")]
        public async Task<ActionResult> Resume(long id)
        {
            bool result = await _taskSchedulingService.ResumeAsync(id);
            if (!result)
            {
                return NotFound("未找到可恢复的任务：" + id);
            }

            return Ok(new { success = true, id });
        }

        /// <summary>重发RGV复位：接货异常处理中重新写 DB21.0 复位值 3，等待车辆再次请求重发。</summary>
        /// <param name="id">任务主键</param>
        [HttpPost("{id:long}/pickup-reset-resend")]
        public async Task<ActionResult> ResendPickupReset(long id, CancellationToken cancellationToken)
        {
            TaskInfo? task = await _db.Queryable<TaskInfo>().FirstAsync(x => x.id == id);
            if (task == null)
            {
                return NotFound("未找到任务：" + id);
            }
            if (task.pickupfault == 0 || string.IsNullOrWhiteSpace(task.rgvno))
            {
                return Conflict("当前任务不在接货异常处理状态");
            }
            try
            {
                await _rgv.RequestPickupResetAsync(task.rgvno, checked((int)task.id), cancellationToken);
                return Ok(new { success = true, id });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { message = ex.Message });
            }
            catch (IOException ex)
            {
                return StatusCode(StatusCodes.Status502BadGateway, new { message = ex.Message });
            }
        }

        /// <summary>
        /// 人工核对提前闭单的拆垛检验任务：扫码记录数量达到计划且 WMS 回执确认数量齐全、剩余为 0 时结单。
        /// </summary>
        /// <param name="id">拆垛检验任务主键</param>
        [HttpPost("{id:long}/inspection-check")]
        public async Task<ActionResult> CheckInspection(long id)
        {
            TaskInfo? task = await _db.Queryable<TaskInfo>().FirstAsync(x => x.id == id);
            if (task == null)
            {
                return NotFound("未找到任务：" + id);
            }

            if (task.businesstype != 4)
            {
                return BadRequest("仅拆垛检验任务支持人工核对");
            }

            // 检验不合格停在 95 步的任务不会经过出盘收口，状态一直是 6，
            // 只要扫码/WMS 数量已齐，就允许直接人工核对结单，避免“数据全对却恢复不了”。
            bool closable = task.status == 9
                || (task.status == 6 && task.inspectionresult == 2 && task.flowstep >= 92);
            if (!closable)
            {
                return Conflict("当前任务不是待人工核对状态");
            }

            int scans = await _db.Queryable<ScanRecord>()
                .Where(x => x.palletno == task.palletno && x.receivedat >= task.createtime).CountAsync();
            ScanRecord? receipt = await _db.Queryable<ScanRecord>()
                .Where(x => x.palletno == task.palletno && x.receivedat >= task.createtime
                    && (x.processstatus == "发送成功" || x.processstatus == "补发成功")
                    && x.wmsconfirmedquantity != null)
                .OrderBy(x => x.wmsconfirmedquantity, OrderByType.Desc)
                .OrderBy(x => x.id, OrderByType.Desc)
                .FirstAsync();
            int confirmed = receipt?.wmsconfirmedquantity ?? 0;
            int remaining = receipt?.wmsremainingquantity ?? -1;
            if (scans < task.destackboxcount || confirmed < task.destackboxcount || remaining != 0)
            {
                return Conflict("扫码上报未完成：已扫 " + scans + "/" + task.destackboxcount
                    + "，WMS已确认 " + confirmed + "/" + task.destackboxcount + "，剩余 " + remaining);
            }

            string checkedMessage = "人工核对完成：扫码" + scans + "/" + task.destackboxcount
                + "，WMS确认" + confirmed + "，剩余0";
            int updated = await _db.Updateable<TaskInfo>()
                .SetColumns(x => x.status == 8)
                .SetColumns(x => x.flowstep == 100)
                .SetColumns(x => x.inspectionresult == (short)1)
                .SetColumns(x => x.actualdestackcount == confirmed)
                .SetColumns(x => x.visionscancount == scans)
                .SetColumns(x => x.lasterror == checkedMessage)
                .SetColumns(x => x.updatetime == DateTime.Now)
                .Where(x => x.id == id && (x.status == 9 || x.status == 6))
                .ExecuteCommandAsync();
            if (updated == 0)
            {
                return Conflict("任务状态已变化，请刷新后重试");
            }

            // 人工核对结单同步拆垛数量台账：补齐计划/已拆/已扫，并按 WMS 回执标记上报完成，
            // 避免台账一直停留在未上报状态、后续扫码继续绑定到已完成的托盘。
            await DestackQuantityStore.SetPlcQuantityAsync(_db, task.palletno, task.stationno, task.id,
                confirmed, task.destackboxcount, scans, CancellationToken.None);
            await DestackQuantityStore.UpdateWmsReceiptAsync(_db, task.palletno, confirmed, 0,
                CancellationToken.None, task.id);

            return Ok(new { success = true, id, scans, confirmed });
        }

        /// <summary>
        /// 按实际箱数放行出盘任务：整拆托盘 PLC 实际已拆数量少于整托计划时，出盘会因“余箱不为0”被拦。
        /// 人工核对现场后填写实际箱数，系统按该数量换算剩余并继续出盘，不用再改库。
        /// </summary>
        /// <param name="id">拆垛出盘任务主键</param>
        /// <param name="request">实际箱数及原因</param>
        [HttpPost("{id:long}/out-count-confirm")]
        public async Task<ActionResult> ConfirmOutCount(long id, [FromBody] OutCountConfirmRequest request)
        {
            TaskInfo? task = await _db.Queryable<TaskInfo>().FirstAsync(x => x.id == id);
            if (task == null)
            {
                return NotFound("未找到任务：" + id);
            }
            if (task.businesstype != 2)
            {
                return BadRequest("仅拆垛出盘任务支持按实际箱数放行");
            }
            if (task.status is 8 or 9)
            {
                return Conflict("任务已结束，不能修改出盘数量");
            }
            // 只有整拆托盘会用“整托计划 − PLC 实际已拆”换算余箱；零拆托盘的整托箱数另有来源，
            // 放行时覆盖会把它改坏（例如 27 被改成 17），所以零拆不支持该入口。
            if (task.wholepallet != 1)
            {
                return BadRequest("按实际箱数放行仅适用于整拆托盘；零拆托盘请核对拆垛数量或走强制结束");
            }
            if (request.ActualCount is < 0 or > 10000)
            {
                return BadRequest("实际箱数必须为 0~10000 的整数");
            }

            // 出盘任务用同托盘入盘/检验任务的整托箱数换算剩余数量，这里以现场实际箱数覆盖。
            int updated = await _db.Updateable<TaskInfo>()
                .SetColumns(x => x.boxcount == request.ActualCount)
                .SetColumns(x => x.updatetime == DateTime.Now)
                .Where(x => x.groupno == task.groupno && x.palletno == task.palletno
                    && x.businesstype != 2 && x.boxcount > 0)
                .ExecuteCommandAsync();
            if (updated == 0)
            {
                return Conflict("未找到同托盘的入盘/检验任务，无法按实际箱数换算，请改走强制结束");
            }

            string message = "人工核对实际箱数 " + request.ActualCount + "，继续出盘"
                + (string.IsNullOrWhiteSpace(request.Reason) ? "" : "；原因：" + request.Reason.Trim());
            await _db.Updateable<TaskInfo>()
                .SetColumns(x => x.status == 2)
                .SetColumns(x => x.lasterror == message)
                .SetColumns(x => x.updatetime == DateTime.Now)
                .Where(x => x.id == id)
                .ExecuteCommandAsync();

            return Ok(new { success = true, id, actualCount = request.ActualCount });
        }

        /// <summary>强制结束请求体。</summary>
        public class ForceFinishTaskRequest
        {
            /// <summary>强制结束原因，写入任务最近反馈，便于事后追溯。</summary>
            public string? Reason { get; set; }
        }

        /// <summary>按实际箱数放行出盘请求体。</summary>
        public class OutCountConfirmRequest
        {
            /// <summary>现场核对后的实际已拆/整托箱数。</summary>
            public int ActualCount { get; set; }

            /// <summary>放行原因，写入任务最近反馈，便于事后追溯。</summary>
            public string? Reason { get; set; }
        }
    }
}
