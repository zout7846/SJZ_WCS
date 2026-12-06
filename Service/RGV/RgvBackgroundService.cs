using Interface.Logs;
using Interface.PLC;
using Microsoft.Extensions.Configuration;
using Model.Logs;
using Model.Tasks;

namespace Service.RGV;

/// <summary>每台车独立采集 RGV 协议状态。TCP 相机由接货核验按需触发。</summary>
public sealed class RgvBackgroundService(
    IConfiguration configuration, ILogService logs, RgvService rgv, IPlcService plc)
{
    public Task RunPhaseAsync(TaskGroup group, CancellationToken token)
    {
        int intervalMs = Math.Max(100, configuration.GetValue("RgvSettings:IntervalMs", 250));
        List<Task> loops = new();
        foreach (string name in TaskGroupHelper.GetRgvNos(group))
        {
            if (plc.GetConfig(name) != null)
                loops.Add(PollRgvAsync(name, intervalMs, token));
        }
        return Task.WhenAll(loops);
    }

    private async Task PollRgvAsync(string name, int intervalMs, CancellationToken token)
    {
        if (!configuration.GetValue("RgvSettings:Enabled", true)) return;
        while (!token.IsCancellationRequested)
        {
            try { await rgv.RefreshAsync(name, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logs.WriteException(LogCategory.System, LogRiskLevel.High, name,
                    "Poll", "RGV 状态采集异常", ex);
            }
            await Task.Delay(intervalMs, token);
        }
    }
}
