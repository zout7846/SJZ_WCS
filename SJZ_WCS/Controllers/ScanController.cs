using Interface.Scan;
using Microsoft.AspNetCore.Mvc;
using Model.Dtos;

namespace SJZ_WCS.Controllers
{
    /// <summary>
    /// 扫码端连接监测和识别结果上报。
    /// </summary>
    [ApiController]
    [Route("api/scan")]
    public class ScanController : ControllerBase
    {
        private readonly IScanRecordService _scanRecordService;

        public ScanController(IScanRecordService scanRecordService)
        {
            _scanRecordService = scanRecordService;
        }

        /// <summary>读取指定站群的 PLC 扫码收到标志，检查通信是否正常。</summary>
        [HttpGet("health")]
        public async Task<IActionResult> Health([FromQuery] int stationGroup, CancellationToken cancellationToken)
        {
            ScanReportResult result = await _scanRecordService.CheckConnectionAsync(stationGroup, cancellationToken);
            return StatusCode(result.Code, new ScanReportResponse
            {
                Code = result.Code,
                Success = result.Success,
                Message = result.Message
            });
        }

        /// <summary>
        /// 接收一条扫码上报。
        /// POST /api/scan/report
        /// </summary>
        /// <param name="request">站群、识别状态及扫码信息</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <returns>标准响应：{ code, success, message, data }</returns>
        [HttpPost("report")]
        public async Task<IActionResult> Report([FromBody] ScanReportRequest request,
            CancellationToken cancellationToken)
        {
            string sourceIp = "";
            if (HttpContext.Connection.RemoteIpAddress != null)
            {
                /// 记录系统日志时，记录对端 IP（扫码端）便于追溯
                sourceIp = HttpContext.Connection.RemoteIpAddress.ToString();
            }
            // 调用服务层处理扫码上报，返回结果（成功或失败）
            ScanReportResult result = await _scanRecordService.ReportAsync(request, sourceIp, cancellationToken);

            if (!result.Success)
            {
                ScanReportResponse errorResponse = new ScanReportResponse();
                errorResponse.Success = false;
                errorResponse.Code = result.Code;
                errorResponse.Message = result.Message;
                if (result.RecordId != 0)
                {
                    errorResponse.Data = new ScanReportData
                    {
                        RecordId = result.RecordId,
                        Count = result.Count,
                        Date = result.ReceivedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        Duplicate = result.Duplicate
                    };
                }

                return StatusCode(result.Code, errorResponse);
            }

            ScanReportData data = new ScanReportData();
            data.Count = result.Count;
            data.RecordId = result.RecordId;
            /// 接收时间按 yyyy-MM-dd HH:mm:ss 返回（对端便于直接展示，不带时区和小数秒）
            data.Date = result.ReceivedAt.ToString("yyyy-MM-dd HH:mm:ss");
            data.Duplicate = result.Duplicate;

            ScanReportResponse response = new ScanReportResponse();
            response.Success = true;
            response.Code = result.Code;
            // 重复上报需要在消息里带出累计重试次数；正常上报仍返回 ok。
            response.Message = result.Duplicate ? result.Message : "ok";
            response.Data = data;

            return Ok(response);
        }

        /// <summary>
        /// 漏扫补录：托盘拆垛完成发现少扫时，按实际监管码补一条记录。
        /// POST /api/scan/missing
        /// </summary>
        [HttpPost("missing")]
        public async Task<IActionResult> Missing([FromBody] MissingScanRequest request,
            CancellationToken cancellationToken)
        {
            string sourceIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
            ScanReportResult result = await _scanRecordService.ReportMissingAsync(request, sourceIp, cancellationToken);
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
