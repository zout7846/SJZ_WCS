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
    public async Task<ActionResult> ResetPickup(long taskId, [FromBody] PickupResetRequest request, CancellationToken token)
    {
        var state = operations.GetState(TaskGroup.Group1);
        if (!state.Enabled || state.Stopping) return Conflict(new { message = "请先启用一期" });
        try
        {
            await business.QueuePickupResetAsync(taskId, request.CorrectedCode, request.Rescan, token);
            return Accepted();
        }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
    }
}

public sealed record PickupResetRequest(string? CorrectedCode, bool Rescan);
