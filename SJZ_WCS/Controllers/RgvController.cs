using Interface.PLC;
using Microsoft.AspNetCore.Mvc;
using Model.RGV;

namespace SJZ_WCS.Controllers;

/// <summary>RGV 专用监控与任务下发；不会把下发成功当作任务执行完成。</summary>
[ApiController]
[Route("api/rgv")]
public sealed class RgvController(IRgvService rgv) : ControllerBase
{
    /// <summary>全部 RGV 的最近采集结果，包含新鲜度、协议地址和未就绪原因。</summary>
    [HttpGet]
    public ActionResult GetAll() => Ok(new { items = rgv.GetSnapshots() });

    /// <summary>采集单车状态。GET 只读设备，不做握手清零或隐式任务下发。</summary>
    [HttpGet("{name}/snapshot")]
    public async Task<ActionResult> GetSnapshot(string name, CancellationToken cancellationToken)
    {
        if (rgv.GetSnapshot(name) == null) return NotFound(new { message = "未找到 RGV：" + name });
        return Ok(await rgv.RefreshAsync(name, cancellationToken));
    }

    /// <summary>下发任务号及本阶段的接货或送货目标。</summary>
    [HttpPost("{name}/tasks")]
    public async Task<ActionResult> Dispatch(string name, [FromBody] RgvDispatchRequest request, CancellationToken cancellationToken)
    {
        if (rgv.GetSnapshot(name) == null) return NotFound(new { message = "未找到 RGV：" + name });
        var result = await rgv.DispatchAsync(name, request, cancellationToken);
        if (result.Success) return Ok(result);
        return StatusCode(result.CommunicationFailure ? StatusCodes.Status502BadGateway : StatusCodes.Status409Conflict, result);
    }
}
