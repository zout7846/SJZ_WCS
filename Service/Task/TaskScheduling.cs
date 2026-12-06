using Interface.Scheduling;
using Model.Entities;
using Model.Tasks;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>四组业务的调用入口，仅负责启动及人工干预；不再包含跨组大状态机。</summary>
    public class TaskScheduling : ITaskSchedulingService
    {
        private readonly ISqlSugarClient _db;
        private readonly PlcBusinessBase[] _groups;

        public TaskScheduling(ISqlSugarClient db, Plc1Business group1, Plc2Business group2,
            Plc3Business group3, Plc4Business group4)
        {
            _db = db;
            _groups = new PlcBusinessBase[] { group1, group2, group3, group4 };
        }

        /// <summary>
        /// 启动四条独立长循环。WhenAll只在服务停止时汇合，不在每一轮等待最慢组。
        /// Task.Run使一组同步日志或数据库耗时也不会阻塞其他组开始运行。
        /// </summary>
        public async Task RunAsync(int intervalMs, CancellationToken token)
        {
            List<Task> workers = new List<Task>();
            foreach (PlcBusinessBase group in _groups)
            {
                workers.Add(Task.Run(() => group.RunAsync(intervalMs, token), token));
            }
            await Task.WhenAll(workers);
        }

        /// <summary>启用单期对应的任务循环。</summary>
        public Task RunAsync(TaskGroup group, int intervalMs, CancellationToken token)
            => _groups[(int)group - 1].RunAsync(intervalMs, token);

        /// <summary>人工暂停/恢复在所属组锁内执行，不同时操作另外三组。</summary>
        public async Task<bool> PauseAsync(long taskId)
        {
            PlcBusinessBase? group = await FindGroupAsync(taskId);
            if (group == null) return false;
            return await group.SetPausedAsync(taskId, true);
        }

        public async Task<bool> ResumeAsync(long taskId)
        {
            PlcBusinessBase? group = await FindGroupAsync(taskId);
            if (group == null) return false;
            return await group.SetPausedAsync(taskId, false);
        }

        public async Task<bool> ResolveAsync(long taskId, bool accepted)
        {
            PlcBusinessBase? group = await FindGroupAsync(taskId);
            if (group == null) return false;
            return await group.ResolveAsync(taskId, accepted);
        }

        private async Task<PlcBusinessBase?> FindGroupAsync(long taskId)
        {
            using ISqlSugarClient db = _db.CopyNew();
            TaskInfo? row = await db.Queryable<TaskInfo>().FirstAsync(x => x.id == taskId);
            if (row == null) return null;
            foreach (PlcBusinessBase group in _groups)
            {
                if (group.GroupNo == row.groupno) return group;
            }
            return null;
        }
    }
}
