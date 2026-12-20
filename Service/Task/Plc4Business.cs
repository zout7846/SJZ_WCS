using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Microsoft.Extensions.Configuration;
using Model.RGV;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>PLC4：6705、6706，车7；叠盘机 6707/6708。</summary>
    public class Plc4Business : DestackerFlowBusiness
    {
        public Plc4Business(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic, IConfiguration configuration)
            : base(db, plc, rgv, wms, logs, traffic, configuration, DestackerGroupProfile.For(4))
        {
        }
    }
}
