using Microsoft.AspNetCore.Mvc;
using Model.Entities;
using SqlSugar;

namespace SJZ_WCS.Controllers
{
    /// <summary>
    /// 托盘上报记录查询：查询 destackquantity 台账中的计划数量、PLC 已拆垛数量、
    /// 已扫码数量和 WMS 上报结果。
    /// </summary>
    [ApiController]
    [Route("api/destack-quantity")]
    public class DestackQuantityController : ControllerBase
    {
        private readonly ISqlSugarClient _db;

        /// <summary>构造托盘上报记录控制器。</summary>
        /// <param name="db">SqlSugar 客户端（查询台账与任务号）</param>
        public DestackQuantityController(ISqlSugarClient db)
        {
            _db = db;
        }

        /// <summary>
        /// 分页查询托盘上报台账（过滤条件都可空）。
        /// </summary>
        /// <param name="keyword">托盘号（模糊匹配）</param>
        /// <param name="stationno">拆垛工位号（精确匹配）</param>
        /// <param name="wmsreportsuccess">WMS 上报结果：0 未上报/失败，1 成功</param>
        /// <param name="from">创建时间起始（含）</param>
        /// <param name="to">创建时间结束（含）</param>
        /// <param name="page">页码，从 1 开始</param>
        /// <param name="size">每页条数，1~100，默认 20</param>
        [HttpGet]
        public ActionResult GetPage([FromQuery] string? keyword = null,
            [FromQuery] int? stationno = null, [FromQuery] int? wmsreportsuccess = null,
            [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
            [FromQuery] int page = 1, [FromQuery] int size = 20)
        {
            if (page < 1) return BadRequest("page 必须大于等于 1");
            if (size < 1 || size > 100) return BadRequest("size 取值范围 1~100");

            ISugarQueryable<DestackQuantityRecord> query = _db.Queryable<DestackQuantityRecord>();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                string key = keyword.Trim();
                query = query.Where(x => x.palletno.Contains(key));
            }
            if (stationno.HasValue) query = query.Where(x => x.stationno == stationno.Value);
            if (wmsreportsuccess.HasValue) query = query.Where(x => x.wmsreportsuccess == wmsreportsuccess.Value);
            if (from.HasValue) query = query.Where(x => x.createtime >= from.Value);
            if (to.HasValue) query = query.Where(x => x.createtime <= to.Value);

            int total = query.Count();
            List<DestackQuantityRecord> items = query.OrderByDescending(x => x.id)
                .Skip((page - 1) * size).Take(size).ToList();

            // 台账只存任务主键，列表补出任务号，便于和任务调度页面核对。
            long[] taskIds = items.Where(x => x.taskid > 0).Select(x => x.taskid).Distinct().ToArray();
            Dictionary<long, string> taskNos = taskIds.Length == 0
                ? new Dictionary<long, string>()
                : _db.Queryable<TaskInfo>().Where(x => taskIds.Contains(x.id)).ToList()
                    .ToDictionary(x => x.id, x => x.taskno);

            return Ok(new
            {
                success = true,
                total,
                page,
                size,
                items = items.Select(x => new
                {
                    x.id,
                    x.palletno,
                    x.stationno,
                    x.taskid,
                    x.planquantity,
                    x.plcdestackedquantity,
                    x.scannedquantity,
                    x.wmsreportsuccess,
                    x.wmsconfirmedquantity,
                    x.wmsremainingquantity,
                    x.createtime,
                    x.updatetime,
                    taskno = taskNos.TryGetValue(x.taskid, out string? no) ? no : null
                })
            });
        }
    }
}
