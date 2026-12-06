using Interface.Logs;
using Microsoft.Extensions.Configuration;
using Model.Logs;
using Model.Tasks;

namespace Service.Tasks
{
    /// <summary>单期运行时的任务调度入口。</summary>
    public class TaskSchedulingBackgroundService
    {
        private readonly TaskScheduling _tasks;
        private readonly IConfiguration _configuration;
        private readonly ILogService _logs;

        public TaskSchedulingBackgroundService(TaskScheduling tasks, IConfiguration configuration, ILogService logs)
        {
            _tasks = tasks;
            _configuration = configuration;
            _logs = logs;
        }

        public async Task RunPhaseAsync(TaskGroup group, CancellationToken token)
        {
            if (_configuration.GetValue("TaskSettings:Enabled", true) == false)
            {
                _logs.WriteSystem(LogRiskLevel.Low, "任务调度", "Startup", "自动车辆任务调度已关闭");
                return;
            }
            int intervalMs = _configuration.GetValue("TaskSettings:IntervalMs", 500);
            if (intervalMs < 100) throw new InvalidOperationException("任务循环间隔不得小于100ms");
            try
            {
                _logs.WriteSystem(LogRiskLevel.Low, "任务调度", "Startup", TaskGroupHelper.GetPlccode(group) + " 业务已启用，轮询间隔 " + intervalMs + "ms");
                await _tasks.RunAsync(group, intervalMs, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 应用停止时等待各组释放通信和数据库资源，不记录为任务异常。
            }
        }
    }
}
