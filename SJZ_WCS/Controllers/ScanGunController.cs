using Interface.Scan;
using Microsoft.AspNetCore.Mvc;
using Model.Dtos;

namespace SJZ_WCS.Controllers
{
    /// <summary>
    /// 扫码枪补发接口：模式下发、视觉 NG 补发和漏扫补箱。
    /// </summary>
    [ApiController]
    [Route("api/scan/gun")]
    public class ScanGunController : ControllerBase
    {
        private readonly IScanRecordService _scanRecordService;

        public ScanGunController(IScanRecordService scanRecordService)
        {
            _scanRecordService = scanRecordService;
        }

        /// <summary>
        /// 扫码枪轮询：返回当前站群模式、活动托盘和扫码进度。
        /// GET /api/scan/gun/config?stationGroup=61
        /// </summary>
        [HttpGet("config")]
        public async Task<IActionResult> Config([FromQuery] int stationGroup,
            CancellationToken cancellationToken)
        {
            ScanGunConfigResult result = await _scanRecordService.GetGunConfigAsync(stationGroup, cancellationToken);
            return StatusCode(result.Code, result);
        }

        /// <summary>
        /// 扫码枪补发视觉 NG 或漏扫补箱。
        /// POST /api/scan/gun/report
        /// </summary>
        [HttpPost("report")]
        public async Task<IActionResult> Report([FromBody] ScanGunReportRequest request,
            CancellationToken cancellationToken)
        {
            string sourceIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
            ScanGunReportResult result = await _scanRecordService.GunReportAsync(request, sourceIp, cancellationToken);
            return StatusCode(result.Code, result);
        }
    }
}
