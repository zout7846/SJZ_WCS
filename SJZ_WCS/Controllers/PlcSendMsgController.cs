using Interface.PLC;
using Microsoft.AspNetCore.Mvc;
using Model.Entities;
using Service.Protocol;
using SqlSugar;

namespace SJZ_WCS.Controllers
{
    /// <summary>
    /// PLC 发送缓存接口：写入队列、分页查询、手动重发。
    /// 业务下发统一走缓存（先落库再发送），调试用的直写接口见 /api/plc/{name}/db。
    /// </summary>
    [ApiController]
    [Route("api/plc/sendmsg")]
    public class PlcSendMsgController : ControllerBase
    {
        private readonly ISqlSugarClient _db;
        private readonly IPlcService _plcService;

        /// <summary>
        /// 构造发送缓存控制器。
        /// </summary>
        /// <param name="db">SqlSugar 客户端（分页查询发送缓存）</param>
        /// <param name="plcService">PLC 服务（入队与重发）</param>
        public PlcSendMsgController(ISqlSugarClient db, IPlcService plcService)
        {
            _db = db;
            _plcService = plcService;
        }

        /// <summary>分页查询发送缓存（status、plccode 都可空，不传即不过滤）</summary>
        /// <param name="status">状态：0待发送 1已发送 2失败待重试 3已放弃</param>
        /// <param name="plccode">设备编号，如 PLC1</param>
        /// <param name="page">页码，从 1 开始</param>
        /// <param name="size">每页条数，1~100，默认 20</param>
        [HttpGet]
        public ActionResult GetPage([FromQuery] int? status = null, [FromQuery] string? plccode = null,
            [FromQuery] int page = 1, [FromQuery] int size = 20)
        {
            if (page < 1)
            {
                return BadRequest("page 必须大于等于 1");
            }

            if (size < 1 || size > 100)
            {
                return BadRequest("size 取值范围 1~100");
            }

            ISugarQueryable<PlcSendMsg> query = _db.Queryable<PlcSendMsg>();
            if (status.HasValue)
            {
                query = query.Where(x => x.status == status.Value);
            }

            if (!string.IsNullOrWhiteSpace(plccode))
            {
                query = query.Where(x => x.plccode == plccode);
            }

            int total = query.Count();
            ISugarQueryable<PlcSendMsg> pageQuery = query.OrderByDescending(x => x.createtime);
            pageQuery = pageQuery.Skip((page - 1) * size);
            pageQuery = pageQuery.Take(size);
            List<PlcSendMsg> items = pageQuery.ToList();

            return Ok(new
            {
                success = true,
                total,
                page,
                size,
                items
            });
        }

        /// <summary>写入一条发送缓存，由后台服务负责实际下发</summary>
        /// <param name="request">缓存请求：设备、DB、偏移、hex 报文、业务信息</param>
        [HttpPost]
        public ActionResult Enqueue([FromBody] PlcSendMsgEnqueueRequest request)
        {
            if (request == null)
            {
                return BadRequest("请求体不能为空");
            }

            byte[] payload;
            try
            {
                payload = HexCodec.FromHex(request.Hex);
            }
            catch (FormatException ex)
            {
                return BadRequest(ex.Message);
            }

            try
            {
                long id = _plcService.Enqueue(request.Plccode, request.DbNumber, request.StartByte, payload,
                    request.BusinessType, request.BusinessId);
                return Ok(new
                {
                    success = true,
                    id
                });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>
        /// 按点位入队（业务下发默认方式）：只传工位号 + 信号名 + 值，
        /// 后台下发时按代码点位定位偏移并按位写，失败自动重试。
        /// </summary>
        [HttpPost("signal")]
        public ActionResult EnqueueSignal([FromBody] PlcSendMsgSignalRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Plccode)
                || string.IsNullOrWhiteSpace(request.SignalName))
            {
                return BadRequest("plccode 与 signalname 不能为空");
            }

            try
            {
                long id = _plcService.EnqueueSignal(request.Plccode, request.StationNo, request.SignalName,
                    request.Value ?? "", request.BusinessType, request.BusinessId, request.DbNumber);
                return Ok(new { success = true, id });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>重试尚未成功的记录，恢复待发送状态。</summary>
        /// <param name="id">缓存记录主键</param>
        [HttpPost("{id:long}/retry")]
        public ActionResult Retry(long id)
        {
            bool result = _plcService.RetrySendMsg(id);
            if (!result)
            {
                return NotFound("未找到可重发的发送缓存：" + id);
            }

            return Ok(new
            {
                success = true,
                id
            });
        }

        /// <summary>将一条已发送报文另行入队，保留原发送记录。</summary>
        [HttpPost("{id:long}/resend")]
        public ActionResult Resend(long id)
        {
            try
            {
                long? newId = _plcService.ResendSentMsg(id);
                if (newId == null) return NotFound(new { message = "未找到发送记录：" + id });
                return Accepted(new { success = true, id = newId.Value, originalId = id });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { message = ex.Message });
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                return BadRequest(new { message = ex.Message });
            }
        }
    }

    /// <summary>按点位写入发送缓存的请求体。</summary>
    public class PlcSendMsgSignalRequest
    {
        // 目标设备编号，如 PLC1
        public string Plccode { get; set; } = "";

        // 工位号（点位表里的 stationno，如 6105）
        public int StationNo { get; set; }

        // 信号名称（与点位表 signalname 一致）
        public string SignalName { get; set; } = "";

        // 写入值：bool 用 true/false 或 1/0，int 用十进制，string 直接传文本
        public string? Value { get; set; }

        // DB 号消歧：同名同工位信号在 DB500/DB600 都存在时指定，0 = 优先写入块 DB500
        public int DbNumber { get; set; }

        // 业务类型（可空）
        public string? BusinessType { get; set; }

        // 关联业务号/任务号（可空）
        public string? BusinessId { get; set; }
    }

    /// <summary>写入发送缓存的请求体（整块字节数组，保留原始字节与兼容历史调用）。</summary>
    public class PlcSendMsgEnqueueRequest
    {
        // 目标设备编号，如 PLC1
        public string Plccode { get; set; } = "";

        // 目标 DB 号，如 500
        public int DbNumber { get; set; }

        // 起始字节
        public int StartByte { get; set; }

        // 要写入的字节内容（hex 字符串，可带空格/短横线/0x）
        public string Hex { get; set; } = "";

        // 业务类型（可空）
        public string? BusinessType { get; set; }

        // 关联业务号/任务号（可空）
        public string? BusinessId { get; set; }
    }
}
