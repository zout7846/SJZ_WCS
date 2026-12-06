using Interface.Logs;
using Interface.PLC;
using Interface.Scheduling;
using Model.RGV;
using SqlSugar;

namespace Service.Tasks
{
    /// <summary>PLC2：6305、6306、6405、6406，车3/车4。</summary>
    public class Plc2Business : DestackerFlowBusiness
    {
        public Plc2Business(ISqlSugarClient db, IPlcService plc, IRgvService rgv,
            IWmsTaskClient wms, ILogService logs, RgvTraffic traffic)
            : base(db, plc, rgv, wms, logs, traffic, DestackerGroupProfile.For(2))
        {
        }
    }
}
