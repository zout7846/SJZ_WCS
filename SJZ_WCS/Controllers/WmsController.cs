using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Interface.Scheduling;
using Microsoft.AspNetCore.Mvc;
using Model.Dtos;

namespace SJZ_WCS.Controllers;

[ApiController]
[Route("api/wms")]
public sealed class WmsController(IWmsTaskClient wms) : ControllerBase
{
    /// <summary>查询 WMS 出库进度。省略 orderNo 时按出库口返回当前订单。</summary>
    [HttpGet("outbound/orders/progress")]
    public Task<ActionResult> GetOutboundProgress([FromQuery] string? orderNo, CancellationToken token)
        => ExecuteAsync(() => wms.QueryProgressAsync(orderNo, token), "WMS 出库进度暂不可用");

    /// <summary>按 WMS 文档的 POST 方式查询出库进度，传空对象查询全部销售出库单。</summary>
    [HttpPost("outbound/orders/progress")]
    public Task<ActionResult> QueryOutboundProgress([FromBody] WmsProgressQuery? request, CancellationToken token)
        => ExecuteAsync(() => wms.QueryProgressAsync(request?.OrderNo, token), "WMS 出库进度暂不可用");

    /// <summary>查看当前 WMS 连接配置，便于 Scalar 测试前确认地址。</summary>
    [HttpGet("config")]
    public ActionResult GetConfig([FromServices] IConfiguration configuration)
        => Ok(new
        {
            baseUrl = configuration["Wms:BaseUrl"],
            timeoutSeconds = configuration.GetValue("Wms:TimeoutSeconds", 5),
            boxUnit = configuration["Wms:BoxUnit"]
        });

    [HttpPost("outbound/pallets/query")]
    public Task<ActionResult> QueryOutboundPallet([FromBody] WmsOutboundPalletQuery request, CancellationToken token)
        => ExecuteAsync(async () =>
        {
            JsonElement? data = await wms.QueryOutboundPalletAsync(request, token);
            if (data == null) return null;
            JsonObject result = JsonNode.Parse(data.Value.GetRawText())!.AsObject();
            // JavaScript 的 Number 无法精确表示所有 Int64 任务号。
            if (result["task"] is JsonObject task && task["taskId"] is JsonValue id && id.TryGetValue(out long taskId))
                task["taskId"] = taskId.ToString(CultureInfo.InvariantCulture);
            return result;
        }, "WMS 暂未返回托盘查询结果");

    [HttpPost("outbound/reports")]
    public Task<ActionResult> ReportOutbound([FromBody] WmsOutboundReportRequest request, CancellationToken token)
    {
        // Scalar 手工测试可省略流水；正式任务流始终传稳定流水，重试保持幂等。
        if (string.IsNullOrWhiteSpace(request.RequestId))
            request = request with { RequestId = Guid.NewGuid().ToString("N") };
        return ExecuteAsync(() => wms.ReportOutboundAsync(request, token),
            "WMS 出库实绩回执待确认，请沿用本次请求流水");
    }

    [HttpPost("inbound/pick-returns")]
    public Task<ActionResult> RequestPickReturn([FromBody] WmsPickReturnRequest request, CancellationToken token)
    {
        // Scalar 手工测试可省略流水；正式任务流始终传稳定流水，重试保持幂等。
        if (string.IsNullOrWhiteSpace(request.RequestId))
            request = request with { RequestId = Guid.NewGuid().ToString("N") };
        return ExecuteAsync(() => wms.RequestPickReturnAsync(request, token),
            "WMS 零拣回库回执待确认，请沿用本次请求流水");
    }

    [HttpPost("inbound/empty-pallets")]
    public Task<ActionResult> RequestEmptyPallets([FromBody] WmsEmptyPalletsRequest request, CancellationToken token)
    {
        // Scalar 手工测试可省略流水；正式任务流始终传稳定流水，重试保持幂等。
        if (string.IsNullOrWhiteSpace(request.RequestId))
            request = request with { RequestId = Guid.NewGuid().ToString("N") };
        return ExecuteAsync(() => wms.RequestEmptyPalletsAsync(request, token),
            "WMS 空盘组入库回执待确认，请沿用本次请求流水");
    }

    private async Task<ActionResult> ExecuteAsync<T>(Func<Task<T?>> action, string pendingMessage)
    {
        try
        {
            T? data = await action();
            return data != null ? Ok(new { data }) : StatusCode(503, new { message = pendingMessage });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (WmsReportRejectedException ex)
        {
            return UnprocessableEntity(new { message = ex.Message });
        }
        catch (WmsInboundConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }
}
