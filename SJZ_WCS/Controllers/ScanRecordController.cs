using Microsoft.AspNetCore.Mvc;
using Interface.Scan;
using Model.Dtos;
using Model.Entities;
using Model.Tasks;
using SqlSugar;

namespace SJZ_WCS.Controllers
{
    /// <summary>
    /// 扫码记录查询和人工补发入口。视觉实时上报见 <see cref="ScanController"/>。
    /// </summary>
    [ApiController]
    [Route("api/scan/records")]
    public class ScanRecordController : ControllerBase
    {
        private readonly ISqlSugarClient _db;
        private readonly IScanRecordService _scanRecordService;

        /// <summary>构造扫码记录查询控制器。</summary>
        /// <param name="db">SqlSugar 客户端</param>
        public ScanRecordController(ISqlSugarClient db, IScanRecordService scanRecordService)
        {
            _db = db;
            _scanRecordService = scanRecordService;
        }

        /// <summary>
        /// 分页查询扫码记录（过滤条件都可空）。
        /// </summary>
        /// <param name="keyword">关键字：托盘号、追溯码、内部码或产品批号（模糊匹配）</param>
        /// <param name="from">接收时间起（含）</param>
        /// <param name="to">接收时间止（含）</param>
        /// <param name="page">页码，从 1 开始</param>
        /// <param name="size">每页条数，1~100，默认 20</param>
        [HttpGet]
        public ActionResult GetPage([FromQuery] string? keyword = null,
            [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
            [FromQuery] int page = 1, [FromQuery] int size = 20, [FromQuery] bool all = false)
        {
            if (page < 1)
            {
                return BadRequest("page 必须大于等于 1");
            }

            if (!all && (size < 1 || size > 100))
            {
                return BadRequest("size 取值范围 1~100");
            }

            ISugarQueryable<ScanRecord> query = _db.Queryable<ScanRecord>();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                string key = keyword.Trim();
                query = query.Where(x => x.palletno!.Contains(key) || x.tracecode.Contains(key)
                    || x.internalcode.Contains(key) || x.productbatchno.Contains(key));
            }

            if (from.HasValue)
            {
                query = query.Where(x => x.receivedat >= from.Value);
            }

            if (to.HasValue)
            {
                query = query.Where(x => x.receivedat <= to.Value);
            }

            int total = query.Count();
            ISugarQueryable<ScanRecord> pageQuery = query.OrderByDescending(x => x.receivedat).OrderByDescending(x => x.id);
            if (!all)
            {
                pageQuery = pageQuery.Skip((page - 1) * size).Take(size);
            }
            List<ScanRecord> items = pageQuery.ToList();

            // 扫码记录只存 WCS 本地 taskid，追踪时更需要 WMS 出库任务号，按 taskid 关联带出。
            List<long> taskIds = items.Where(x => x.taskid.HasValue).Select(x => x.taskid!.Value).Distinct().ToList();
            Dictionary<long, TaskInfo> tasks = taskIds.Count == 0
                ? new Dictionary<long, TaskInfo>()
                : _db.Queryable<TaskInfo>()
                    .Where(x => taskIds.Contains(x.id))
                    .ToList()
                    .ToDictionary(x => x.id);
            // 待人工核对的溢出记录没有 taskid，按托盘号补出 WMS 任务号和计划数量，前端才能直接人工补发 WMS。
            List<string> pallets = items.Where(x => !x.taskid.HasValue && !string.IsNullOrWhiteSpace(x.palletno))
                .Select(x => x.palletno!).Distinct().ToList();
            Dictionary<string, TaskInfo> palletTasks = pallets.Count == 0
                ? new Dictionary<string, TaskInfo>()
                : _db.Queryable<TaskInfo>()
                    .Where(x => pallets.Contains(x.palletno)
                        && x.businesstype == PlcTaskBusiness.DestackInspection)
                    .OrderByDescending(x => x.id)
                    .ToList()
                    .GroupBy(x => x.palletno)
                    .ToDictionary(group => group.Key, group => group.First());

            TaskInfo? PalletTask(ScanRecord record)
                => !record.taskid.HasValue && record.palletno != null
                    && palletTasks.TryGetValue(record.palletno, out TaskInfo? palletTask)
                        ? palletTask
                        : null;

            var rows = items.Select(x => new
            {
                x.id,
                x.productiondate,
                x.productbatchno,
                x.expirydate,
                x.tracecode,
                x.internalcode,
                x.sourceip,
                x.scansource,
                x.receivedat,
                x.stationgroup,
                x.recognitionstatus,
                x.processstatus,
                x.processmessage,
                x.taskid,
                x.palletno,
                x.retrycount,
                x.wmsconfirmedquantity,
                x.wmsremainingquantity,
                x.plcpending,
                x.plcresult,
                wmsoutboundtaskid = x.taskid.HasValue && tasks.TryGetValue(x.taskid.Value, out TaskInfo? task)
                    ? task.wmsoutboundtaskid
                    : (long?)PalletTask(x)?.wmsoutboundtaskid,
                planquantity = x.taskid.HasValue && tasks.TryGetValue(x.taskid.Value, out TaskInfo? planTask)
                    ? planTask.destackboxcount
                    : PalletTask(x)?.destackboxcount
            }).ToList();

            return Ok(new
            {
                success = true,
                total,
                page,
                size,
                items = rows
            });
        }

        /// <summary>按主键查询单条扫码记录。</summary>
        /// <param name="id">记录主键</param>
        [HttpGet("{id:long}")]
        public ActionResult GetById(long id)
        {
            ScanRecord? record = _db.Queryable<ScanRecord>().First(x => x.id == id);
            if (record == null)
            {
                return NotFound("未找到扫码记录：" + id);
            }

            long? wmsTaskId = record.taskid.HasValue
                ? _db.Queryable<TaskInfo>().Where(x => x.id == record.taskid.Value)
                    .Select(x => (long?)x.wmsoutboundtaskid).First()
                : !string.IsNullOrWhiteSpace(record.palletno)
                    ? _db.Queryable<TaskInfo>().Where(x => x.palletno == record.palletno)
                        .OrderByDescending(x => x.id)
                        .Select(x => (long?)x.wmsoutboundtaskid).First()
                    : null;
            return Ok(new
            {
                record.id,
                record.productiondate,
                record.productbatchno,
                record.expirydate,
                record.tracecode,
                record.internalcode,
                record.sourceip,
                record.scansource,
                record.receivedat,
                record.stationgroup,
                record.recognitionstatus,
                record.processstatus,
                record.processmessage,
                record.taskid,
                record.palletno,
                record.retrycount,
                record.wmsconfirmedquantity,
                record.wmsremainingquantity,
                record.plcpending,
                record.plcresult,
                wmsoutboundtaskid = wmsTaskId
            });
        }

        /// <summary>使用扫码记录补录任务，或指定 WMS 出库任务和流水号直接回传扫码实绩。</summary>
        [HttpPost("{id:long}/resend")]
        public async Task<IActionResult> Resend(long id, [FromBody] ScanResendRequest request,
            CancellationToken cancellationToken)
        {
            ScanReportResult result = await _scanRecordService.ResendAsync(id, request, cancellationToken);
            ScanReportResponse response = new ScanReportResponse
            {
                Code = result.Code,
                Success = result.Success,
                Message = result.Message,
                Data = result.RecordId == 0 ? null : new ScanReportData
                {
                    RecordId = result.RecordId,
                    Count = result.Count,
                    Date = result.ReceivedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                    Duplicate = result.Duplicate
                }
            };
            return StatusCode(result.Code, response);
        }

        /// <summary>人工删除未成功上传的扫码记录；已成功上传的记录会拒绝删除。</summary>
        [HttpDelete("{id:long}")]
        public async Task<IActionResult> Delete(long id, CancellationToken cancellationToken)
        {
            ScanReportResult result = await _scanRecordService.DeleteFailedAsync(id, cancellationToken);
            ScanReportResponse response = new ScanReportResponse
            {
                Code = result.Code,
                Success = result.Success,
                Message = result.Message,
                Data = result.RecordId == 0 ? null : new ScanReportData
                {
                    RecordId = result.RecordId,
                    Count = result.Count,
                    Date = result.ReceivedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                    Duplicate = result.Duplicate
                }
            };
            return StatusCode(result.Code, response);
        }
    }
}
