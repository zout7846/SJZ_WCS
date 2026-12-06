using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Model.Entities;
using Model.RGV;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>PLC1：6105、6106、6205、6206，车1/车2。</summary>
    public class Plc1Business : DestackerFlowBusiness
    {
        public Plc1Business(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic)
            : base(db, plc, rgv, wms, logs, traffic, DestackerGroupProfile.For(1))
        {
        }

        /// <summary>一期扫码服务按站群查当前拆垛任务，固定使用组1。</summary>
        internal static ISugarQueryable<TaskInfo> ActiveDestacks(ISqlSugarClient db, int stationGroup)
            => DestackerFlowBusiness.ActiveDestacks(db, 1, stationGroup);
    }
}
