using Interface.Logs;
using Interface.PLC;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Model.Logs;
using Model.Tasks;
using Service.RGV;
using Service.Tasks;

namespace Service.PLC
{
    /// <summary>
    /// 分期运行PLC连接、RGV采集、TCP扫码和任务调度。每台设备使用独立维护循环。
    /// </summary>
    public class PlcBackgroundService : BackgroundService
    {
        private readonly IPlcService _plc;
        private readonly IConfiguration _configuration;
        private readonly ILogService _logs;
        private readonly PhaseOperations _operations;
        private readonly RgvBackgroundService _rgv;
        private readonly TaskSchedulingBackgroundService _tasks;

        public PlcBackgroundService(IPlcService plc, IConfiguration configuration, ILogService logs,
            PhaseOperations operations, RgvBackgroundService rgv, TaskSchedulingBackgroundService tasks)
        {
            _plc = plc;
            _configuration = configuration;
            _logs = logs;
            _operations = operations;
            _rgv = rgv;
            _tasks = tasks;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.WhenAll(PhaseOperations.Groups.Select(group =>
                    _operations.RunAsync(group, token => RunPhaseAsync(group, token), stoppingToken)));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // 应用停止，不当作设备故障。
            }
        }

        private async Task RunPhaseAsync(TaskGroup group, CancellationToken token)
        {
            string plcCode = TaskGroupHelper.GetPlccode(group);
            // 现场目前只建设了 PLC1。未在设备表配置的 PLC 不启动本组连接、RGV 和任务调度，
            // 避免误启用建设中的 2～4 期；后续把设备补入 PLCinfo 并重启即可自动生效。
            if (_plc.GetConfig(plcCode) == null)
            {
                _logs.WriteSystem(LogRiskLevel.Low, plcCode, "Startup",
                    plcCode + " 尚未配置，已跳过本期启动（设备建设中）");
                return;
            }
            string[] devices = TaskGroupHelper.GetRgvNos(group).Prepend(plcCode)
                .Where(name => _plc.GetConfig(name) != null).ToArray();
            using var workers = CancellationTokenSource.CreateLinkedTokenSource(token);
            var loops = new List<Task>();
            foreach (string name in devices)
                loops.Add(Task.Run(() => RunDeviceAsync(name, workers.Token)));
            loops.Add(Task.Run(() => _rgv.RunPhaseAsync(group, workers.Token)));
            loops.Add(Task.Run(() => _tasks.RunPhaseAsync(group, workers.Token)));

            // 任一循环故障时让同一期退出并清理连接。任务调度关闭配置等正常返回不影响其他循环。
            try
            {
                var pending = new List<Task>(loops);
                while (pending.Count != 0)
                {
                    Task finished = await Task.WhenAny(pending);
                    pending.Remove(finished);
                    await finished;
                }
            }
            catch (OperationCanceledException) when (workers.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logs.WriteException(LogCategory.System, LogRiskLevel.High, plcCode, "Phase", "本期服务异常退出", ex);
            }
            finally
            {
                workers.Cancel();
                try { await Task.WhenAll(loops); }
                catch (Exception) { /* 已记录导致本期退出的异常。 */ }
                // 先结束轮询和任务处理，再断开 S7，避免关闭后本期后台又发起连接。
                await Task.WhenAll(devices.Select(name => _plc.DisconnectAsync(name)));
            }
        }

        private async Task RunDeviceAsync(string name, CancellationToken token)
        {
            int interval = _configuration.GetValue("PlcSettings:PollIntervalMs", 500);
            int heartbeatTimeout = _configuration.GetValue("PlcSettings:HeartbeatTimeoutMs", 10000);
            int reconnectSeconds = _configuration.GetValue("PlcSettings:ReconnectSeconds", 5);
            int sendSeconds = _configuration.GetValue("SendMsgSettings:PollSeconds", 1);
            int batchSize = _configuration.GetValue("SendMsgSettings:BatchSize", 50);
            bool reconnect = _configuration.GetValue("PlcSettings:AutoReconnect", true);
            bool poll = _configuration.GetValue("PlcSettings:PollEnabled", false);
            if (interval < 100 || heartbeatTimeout <= interval || reconnectSeconds < 1 || sendSeconds < 1 || batchSize < 1)
                throw new InvalidOperationException("PLC轮询、心跳或发送间隔配置不合法");

            // 每设备独立计时；使用单调计时避免系统校时。失败设备不会拖住别设备的计时。
            long nextReconnect = 0;
            long nextSend = 0;
            while (token.IsCancellationRequested == false)
            {
                try
                {
                    long now = Environment.TickCount64;
                    // 启用后立即发起第一次连接，后续是否重连由现场配置决定。
                    bool reconnectNow = nextReconnect == 0 || (reconnect && now >= nextReconnect);
                    bool sendNow = now >= nextSend;
                    if (reconnectNow)
                        nextReconnect = now + reconnectSeconds * 1000L;
                    if (sendNow)
                        nextSend = now + sendSeconds * 1000L;
                    await _plc.MaintainDeviceAsync(name, reconnectNow, poll, sendNow, heartbeatTimeout, batchSize, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logs.WriteException(LogCategory.System, LogRiskLevel.Medium, "PLC/" + name,
                        "Maintenance", "本设备维护异常，其他设备继续运行", ex);
                }
                try
                {
                    await Task.Delay(interval, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
