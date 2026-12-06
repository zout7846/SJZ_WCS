using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Model.RGV;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>PLC3：6505、6506、6605、6606，车5/车6。</summary>
    public class Plc3Business : DestackerFlowBusiness
    {
        public Plc3Business(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic)
            : base(db, plc, rgv, wms, logs, traffic, DestackerGroupProfile.For(3))
        {
        }
    }
}
