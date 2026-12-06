using Interface.PLC;
using Microsoft.AspNetCore.Mvc;
using Model.Tasks;
using Service.PLC;
using Service.RGV;

namespace SJZ_WCS.Controllers;

[ApiController]
[Route("api/phases")]
public sealed class PhasesController(PhaseOperations operations, IPlcService plc, RgvService rgv) : ControllerBase
{
    [HttpGet]
    public ActionResult GetStatus() => Ok(Status());

    /// <summary>批量切换所选期的设备连接和自动调度。</summary>
    [HttpPut]
    public ActionResult SetEnabled([FromBody] PhaseSelection request)
    {
        if (request.Groups is not { Length: > 0 } groups || groups.Any(group => !PhaseOperations.Groups.Contains(group)))
            return BadRequest(new { message = "请选择一期至四期中的至少一期" });
        if (request.Enabled is not bool enabled)
            return BadRequest(new { message = "请选择启用或关闭" });

        foreach (TaskGroup group in groups.Distinct())
            operations.SetEnabled(group, enabled);
        return Ok(Status());
    }

    private object Status() => new
    {
        items = PhaseOperations.Groups.Select(group =>
        {
            var state = operations.GetState(group);
            string plcCode = TaskGroupHelper.GetPlccode(group);
            return new
            {
                number = (int)group,
                plcCode,
                state.Enabled,
                state.Stopping,
                plcConnected = plc.IsConnected(plcCode),
                vehicles = TaskGroupHelper.GetRgvNos(group).Select(name => new
                {
                    name,
                    connected = plc.IsConnected(name),
                    tcpConfigured = rgv.ScannerConfigured(name),
                    tcpScanning = rgv.ScannerScanning(name)
                }).ToArray()
            };
        }).ToArray()
    };
}

public sealed record PhaseSelection(TaskGroup[] Groups, bool? Enabled);
