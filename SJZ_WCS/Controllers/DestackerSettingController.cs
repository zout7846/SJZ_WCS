using Interface.Scheduling;
using Microsoft.AspNetCore.Mvc;
using Model.Tasks;
using Model.Entities;
using SqlSugar;

namespace SJZ_WCS.Controllers
{
    /// <summary>工位业务设置与不确定动作确认；保存配置不会立即向PLC或RGV下发动作。</summary>
    [ApiController]
    [Route("api/task")]
    public class DestackerSettingController : ControllerBase
    {
        private readonly ISqlSugarClient _db;
        private readonly ITaskSchedulingService _tasks;

        public DestackerSettingController(ISqlSugarClient db, ITaskSchedulingService tasks)
        {
            _db = db;
            _tasks = tasks;
        }

        [HttpGet("stations")]
        public async Task<ActionResult> GetSettings()
        {
            List<DestackerStationSetting> rows = await _db.Queryable<DestackerStationSetting>()
                .OrderBy(x => x.StationNo).ToListAsync();
            return Ok(rows);
        }

        /// <summary>三个扫码开关默认true，可按工位独立修改。PLC与RGV归属固定，不允许界面串改其他组设备。</summary>
        [HttpPut("stations/{station:int}")]
        public async Task<ActionResult> SaveSetting(int station, [FromBody] DestackerStationSetting request)
        {
            DestackerStationSetting? existing = await _db.Queryable<DestackerStationSetting>().FirstAsync(x => x.StationNo == station);
            if (existing == null) return NotFound("未找到拆垛工位");
            if (request.StationNo != station || request.PlcCode != existing.PlcCode || request.RgvCode != existing.RgvCode)
                return BadRequest("不允许修改工位与PLC/RGV的对应关系");
            // 产品信息回复不需要车辆路由；接货时再由SetRoute检查两个工位号。
            if ((request.PickupStation != null && request.PickupStation <= 0)
                || (request.ExceptionStation != null && request.ExceptionStation <= 0))
                return BadRequest("接货工位和异常口须为正整数");
            if (request.Enabled)
            {
                string rgvCode = existing.RgvCode;
                bool oldTask = await _db.Queryable<Model.Entities.TaskInfo>().Where(x => x.flowversion != 3
                    && x.rgvno == rgvCode && x.status != 8 && x.status != 9).AnyAsync();
                if (oldTask) return Conflict("本侧RGV仍有旧版本未完成任务，请先核对处理后再启用");
            }
            await _db.Updateable(request).ExecuteCommandAsync();
            return Ok(new { success = true });
        }

        [HttpGet("business/parameters")]
        public async Task<ActionResult> GetParameters()
        {
            // 只列出 WCS 用于送达核验的工位坐标。
            return Ok(await _db.Queryable<PlcBusinessParameter>()
                .Where(x => x.Code.StartsWith("工位:")).OrderBy(x => x.Code).ToListAsync());
        }

        /// <summary>保存行车坐标。0～20000 表示实际位置，xxxxx 表示待确认。</summary>
        [HttpPut("business/parameters")]
        public async Task<ActionResult> SaveParameter([FromBody] PlcBusinessParameter request)
        {
            if (!request.Code.StartsWith("工位:", StringComparison.Ordinal)
                || !await _db.Queryable<PlcBusinessParameter>().AnyAsync(x => x.Code == request.Code))
                return NotFound("未知行车坐标");

            if (request.Value != "xxxxx" && (!int.TryParse(request.Value, out int position) || position is < 0 or > 20000))
                return BadRequest("请输入0～20000坐标，或xxxxx");

            await _db.Updateable(request).ExecuteCommandAsync();
            return Ok(new { success = true });
        }

        /// <summary>按托盘号首位刷新任务表托盘类型：3/7 开头为田字(2)，其余为川字(1)。</summary>
        [HttpPost("business/pallettypes/refresh")]
        public async Task<ActionResult> RefreshPalletTypes()
        {
            List<TaskInfo> tasks = await _db.Queryable<TaskInfo>()
                .Where(x => x.palletno != "").ToListAsync();
            int updated = 0;
            foreach (TaskInfo task in tasks)
            {
                int type = (int)TaskGroupHelper.GetPalletType(task.palletno);
                if (type == task.pallettype) continue;
                await _db.Updateable<TaskInfo>()
                    .SetColumns(x => x.pallettype == type)
                    .Where(x => x.id == task.id).ExecuteCommandAsync();
                updated++;
            }
            return Ok(new { success = true, updated });
        }

        [HttpGet("business/stackers")]
        public async Task<ActionResult> GetStackers()
        {
            return Ok(await _db.Queryable<StackerStationSetting>().OrderBy(x => x.StationNo).ToListAsync());
        }

        [HttpPut("business/stackers/{station:int}")]
        public async Task<ActionResult> SaveStacker(int station, [FromBody] StackerStationSetting request)
        {
            StackerStationSetting? current = await _db.Queryable<StackerStationSetting>().FirstAsync(x => x.StationNo == station);
            if (current == null) return NotFound("未知叠盘机");
            if (request.StationNo != station || request.PlcCode != current.PlcCode)
                return BadRequest("不允许修改叠盘机归属");
            if (request.PalletType != null && request.PalletType <= 0) return BadRequest("托盘类型须为已确认的正整数");
            if (request.PalletType != null && await _db.Queryable<StackerStationSetting>()
                .AnyAsync(x => x.PlcCode == current.PlcCode && x.StationNo != station && x.PalletType == request.PalletType))
                return BadRequest("同一PLC两台叠盘机不能配置相同托盘类型");
            await _db.Updateable(request).ExecuteCommandAsync();
            return Ok(new { success = true });
        }

        [HttpGet("{id:long}/pallets")]
        public async Task<ActionResult> GetPallets(long id)
        {
            return Ok(await _db.Queryable<TaskPalletRecord>().Where(x => x.TaskId == id).OrderBy(x => x.Slot).ToListAsync());
        }

        /// <summary>仅供人工核对不确定的发车/收到标志结果。accepted=true确认已执行，false确认未执行并允许重试。</summary>
        [HttpPost("{id:long}/resolve")]
        public async Task<ActionResult> Resolve(long id, [FromBody] ResolveTaskRequest request)
        {
            if (request.Confirmed == false) return BadRequest("请先核对设备实际状态");
            bool resolved = await _tasks.ResolveAsync(id, request.Accepted);
            if (resolved == false) return Conflict("任务不是待核对状态，或正在保存，请刷新后检查");
            return Ok(new { success = true });
        }
    }

    public class ResolveTaskRequest
    {
        public bool Confirmed { get; set; }
        public bool Accepted { get; set; }
    }
}
