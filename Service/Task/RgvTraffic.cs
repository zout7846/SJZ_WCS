using Interface.PLC;
using Model.Entities;
using Model.RGV;

namespace Service.Tasks
{
    /// <summary>根据车辆任务和货物状态确认送达；位置点只供查看，不参与校验。</summary>
    public class RgvTraffic
    {
        private readonly IRgvService _rgv;
        public RgvTraffic(IRgvService rgv)
        {
            _rgv = rgv;
        }

        /// <summary>无货、输送停止、任务结束、发布标志已消费必须同时满足。</summary>
        public async Task<bool> IsDeliveredAsync(TaskInfo task, CancellationToken token)
        {
            RgvSnapshot snapshot = await _rgv.RefreshAsync(task.rgvno, token);
            RequireFresh(snapshot);
            // RGV 完成送货后会清空车载任务号，因此任务号为 0 或本任务号都算已结束。
            int taskNo = snapshot.Status!.TaskNo;
            return snapshot.Command != null && (taskNo == task.id || taskNo == 0)
                && (snapshot.Command.Response is 0 or 1) && snapshot.Status.GoodsState == 1
                && snapshot.Status.TaskState == 0 && snapshot.Status.RunState == 0;
        }

        private static void RequireFresh(RgvSnapshot snapshot)
        {
            if (snapshot.IsFresh == false || snapshot.Connected == false || snapshot.Status == null)
                throw new IOException("等待" + snapshot.Name + "实时状态：" + snapshot.Error);
        }
    }
}
