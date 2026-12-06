using Interface.PLC;
using Model.Entities;
using Model.RGV;
using Model.Tasks;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>根据车辆状态和目标工位坐标确认送达。</summary>
    public class RgvTraffic
    {
        private readonly ISqlSugarClient _db;
        private readonly IRgvService _rgv;
        public RgvTraffic(ISqlSugarClient db, IRgvService rgv)
        {
            _db = db;
            _rgv = rgv;
        }

        /// <summary>送达坐标、无货、输送停止、任务结束、发布标志已消费必须同时满足。</summary>
        public async Task<bool> IsDeliveredAsync(TaskInfo task, CancellationToken token)
        {
            using ISqlSugarClient db = _db.CopyNew();
            List<PlcBusinessParameter> points = await db.Queryable<PlcBusinessParameter>().ToListAsync();
            int target = Position(points, "工位:" + task.targetstation);
            RgvSnapshot snapshot = await _rgv.RefreshAsync(task.rgvno, token);
            RequireFresh(snapshot);
            return snapshot.Command != null && snapshot.Status!.TaskNo == task.id
                && (snapshot.Command.Response is 0 or 1) && snapshot.Status.GoodsState == 1
                && snapshot.Status.TaskState == 0 && snapshot.Status.RunState == 0
                && snapshot.Status.Position == target;
        }

        public static int Position(List<PlcBusinessParameter> points, string code)
        {
            string text = FindPosition(points, code);
            int value;
            if (int.TryParse(text, out value) == false || value < 0 || value > 20000)
                throw new InvalidOperationException(code + "坐标为" + text + "，请填写现场0～20000坐标");
            return value;
        }

        private static string FindPosition(List<PlcBusinessParameter> points, string code)
        {
            PlcBusinessParameter? point = points.Find(x => x.Code == code);
            if (point == null) return "xxxxx";
            return point.Value;
        }

        private static void RequireFresh(RgvSnapshot snapshot)
        {
            if (snapshot.IsFresh == false || snapshot.Connected == false || snapshot.Status == null)
                throw new IOException("等待" + snapshot.Name + "实时状态：" + snapshot.Error);
        }
    }
}
