using Microsoft.AspNetCore.Mvc;
using Service.PLC;
using Service.Tasks;
using Model.Tasks;

namespace SJZ_WCS.Controllers;

[ApiController]
[Route("api/phase-one")]
public sealed class PhaseOneController(PhaseOperations operations, Plc1Business business) : ControllerBase
{
    [HttpPost("pickup-faults/{taskId:long}/reset")]
    public Task<ActionResult> ResetPickup(long taskId, [FromBody] PickupResetRequest request, CancellationToken token)
        => ApplyPickupRecoveryAsync(taskId, request.CorrectedCode, request.Rescan, token);

    /// <summary>接货异常入口一：人工输入托盘号，以人工值为准复位并重发。</summary>
    [HttpPost("pickup-faults/{taskId:long}/manual-input")]
    public Task<ActionResult> ManualInputPickup(long taskId, [FromBody] PickupManualInputRequest request, CancellationToken token)
        => ApplyPickupRecoveryAsync(taskId, request.CorrectedCode, false, token);

    /// <summary>接货异常入口二：不参考申请，重新触发车载 TCP 相机扫码核验。</summary>
    [HttpPost("pickup-faults/{taskId:long}/rescan")]
    public Task<ActionResult> RescanPickup(long taskId, CancellationToken token)
        => ApplyPickupRecoveryAsync(taskId, null, true, token);

    /// <summary>
    /// 接货异常入口三：现场目视确认后一键核验完成。
    /// 直接取车辆实时返回的 DB22 托盘码作为核验结果，不需要人工输入托盘号。
    /// </summary>
    [HttpPost("pickup-faults/{taskId:long}/verify")]
    public Task<ActionResult> VerifyPickup(long taskId, CancellationToken token)
        => ApplyPickupRecoveryAsync(taskId, null, false, token, useRgvPalletNo: true);

    private async Task<ActionResult> ApplyPickupRecoveryAsync(long taskId, string? correctedCode, bool rescan,
        CancellationToken token, bool useRgvPalletNo = false)
    {
        var state = operations.GetState(TaskGroup.Group1);
        if (!state.Enabled || state.Stopping) return Conflict(new { message = "请先启用一期" });
        try
        {
            await business.QueuePickupResetAsync(taskId, correctedCode, rescan, token, useRgvPalletNo);
            return Accepted();
        }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
    }
}

public sealed record PickupResetRequest(string? CorrectedCode, bool Rescan);

public sealed record PickupManualInputRequest(string? CorrectedCode);
