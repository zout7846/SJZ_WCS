using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Microsoft.Extensions.Configuration;
using Model.Entities;
using Model.RGV;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>PLC1：6105、6106、6205、6206，车1/车2。</summary>
    public class Plc1Business : DestackerFlowBusiness
    {
        public Plc1Business(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic, IConfiguration configuration)
            : base(db, plc, rgv, wms, logs, traffic, configuration, DestackerGroupProfile.For(1))
        {
        }

        /// <summary>一期扫码服务按站群查当前拆垛任务，固定使用组1。</summary>
        internal static ISugarQueryable<TaskInfo> ActiveDestacks(ISqlSugarClient db, int stationGroup)
            => DestackerFlowBusiness.ActiveDestacks(db, 1, stationGroup);

        /// <summary>一期扫码上报可归属的任务：入盘搬运或拆垛检验，不要求拆垛已开始。</summary>
        internal static ISugarQueryable<TaskInfo> ScanOwners(ISqlSugarClient db, int stationGroup)
            => DestackerFlowBusiness.ScanOwners(db, 1, stationGroup);
    }
}
