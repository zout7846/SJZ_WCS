using Interface.PLC;
using Microsoft.AspNetCore.Mvc;

namespace SJZ_WCS.Controllers
{
    /// <summary>
    /// PLC 信号点位接口：查询代码定义以及按点位读写单个信号。
    /// </summary>
    [ApiController]
    [Route("api/plc/signalpoints")]
    public class PlcSignalPointController : ControllerBase
    {
        private readonly IPlcService _plcService;

        /// <summary>构造点位控制器。</summary>
        /// <param name="plcService">PLC 服务</param>
        public PlcSignalPointController(IPlcService plcService)
        {
            _plcService = plcService;
        }

        /// <summary>查询点位配置（可按设备编码、工位号、DB 块号过滤）</summary>
        [HttpGet]
        public ActionResult GetPoints([FromQuery] string? plccode = null,
            [FromQuery] int? stationno = null, [FromQuery] int? dbnumber = null)
        {
            List<Model.PLC.SignalPoint> points = new List<Model.PLC.SignalPoint>(_plcService.GetSignalPoints(plccode));
            if (stationno.HasValue)
            {
                points = points.FindAll(x => x.StationNo == stationno.Value);
            }

            if (dbnumber.HasValue)
            {
                points = points.FindAll(x => x.DbNumber == dbnumber.Value);
            }

            return Ok(new { success = true, total = points.Count, items = points });
        }

        /// <summary>兼容旧客户端。返回当前代码点位数量</summary>
        [HttpPost("reload")]
        public ActionResult Reload()
        {
            return Ok(new { success = true, total = _plcService.GetSignalPoints().Count });
        }

        /// <summary>按工位号 + 信号名读取单个点位的当前值（只按偏移量+长度读）</summary>
        [HttpGet("value")]
        public async Task<ActionResult> ReadValue([FromQuery] string plccode, [FromQuery] int stationno,
            [FromQuery] string signalname, [FromQuery] int dbnumber = 0,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(plccode) || string.IsNullOrWhiteSpace(signalname))
            {
                return BadRequest("plccode 与 signalname 不能为空");
            }

            Model.PLC.SignalValue value = await _plcService.ReadSignalAsync(
                plccode, stationno, signalname, cancellationToken, dbnumber);
            if (!value.Success)
            {
                return StatusCode(StatusCodes.Status502BadGateway, value);
            }

            return Ok(value);
        }

        /// <summary>
        /// 按工位号 + 信号名写入单个点位。bool 传 true/false 或 1/0；int 传十进制；string 直接传文本。
        /// bool 会先读回同字节再改位，不会覆盖同一字节里的其它信号。
        /// </summary>
        [HttpPost("value")]
        public async Task<ActionResult> WriteValue([FromBody] WriteSignalRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Plccode) || string.IsNullOrWhiteSpace(request.SignalName))
            {
                return BadRequest("plccode 与 signalname 不能为空");
            }

            Model.PLC.PlcWriteResult result = await _plcService.WriteSignalAsync(
                request.Plccode, request.StationNo, request.SignalName, request.Value ?? "",
                cancellationToken, request.DbNumber);
            if (!result.Success)
            {
                return StatusCode(StatusCodes.Status502BadGateway, new
                {
                    success = false,
                    error = result.ErrorMessage
                });
            }

            return Ok(new
            {
                success = true,
                request.Plccode,
                request.StationNo,
                request.SignalName,
                request.Value
            });
        }
    }

    /// <summary>单点写入请求体。</summary>
    public class WriteSignalRequest
    {
        // 设备编码，如 PLC1
        public string Plccode { get; set; } = "";

        // 工位号，如 6105
        public int StationNo { get; set; }

        // 信号名称（与代码点位名称一致）
        public string SignalName { get; set; } = "";

        // 写入值：bool 用 true/false 或 1/0，int 用十进制，string 直接传文本
        public string? Value { get; set; }

        // DB 号消歧：同名同工位信号在 DB500/DB600 都存在时指定，0 = 优先写入块 DB500
        public int DbNumber { get; set; }
    }
}
