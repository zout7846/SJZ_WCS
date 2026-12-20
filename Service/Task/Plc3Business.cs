using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Microsoft.Extensions.Configuration;
using Model.RGV;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>PLC3：6505、6506、6605、6606，车5/车6。</summary>
    public class Plc3Business : DestackerFlowBusiness
    {
        public Plc3Business(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic, IConfiguration configuration)
            : base(db, plc, rgv, wms, logs, traffic, configuration, DestackerGroupProfile.For(3))
        {
        }
    }
}
