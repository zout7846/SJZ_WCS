using Model.Entities;
using Model.PLC;
using Model.RGV;
using SqlSugar;

namespace SJZ_WCS.Config
{
    /// <summary>从设备信息表加载 PLC 和 RGV 连接配置。</summary>
    public static class DeviceConfiguration
    {
        /// <summary>读取 PLCinfo 和 RGVinfo；数据库中的修改在应用重启后生效。</summary>
        public static List<PlcConfig> Load(ISqlSugarClient db)
        {
            List<PlcConfig> configs = new List<PlcConfig>();
            List<PLCinfo> plcs = db.Queryable<PLCinfo>().OrderBy(x => x.id).ToList();
            foreach (PLCinfo plc in plcs)
            {
                // 数据表中的端口、机架、插槽和 DB 号是字符串，转换失败应直接暴露配置错误。
                PlcConfig config = new PlcConfig();
                config.Name = plc.plccode;
                config.DisplayName = plc.plcname;
                config.DeviceType = "Destacker";
                config.DeviceNo = plc.deviceno;
                config.Ip = plc.ipaddress;
                config.Protocol = plc.protocol;
                config.CpuType = plc.model;
                config.Port = int.Parse(plc.port);
                config.Rack = int.Parse(plc.rack);
                config.Slot = int.Parse(plc.slot);
                config.ReadDbNumber = int.Parse(plc.readdb);
                config.WriteDbNumber = int.Parse(plc.writedb);
                config.Timeout = plc.timeoutms;
                configs.Add(config);
            }

            List<RGVinfo> rgvs = db.Queryable<RGVinfo>().OrderBy(x => x.id).ToList();
            foreach (RGVinfo rgv in rgvs)
            {
                PlcConfig config = new PlcConfig();
                config.Name = rgv.plccode;
                config.DisplayName = rgv.plcname;
                config.DeviceType = "RGV";
                config.DeviceNo = rgv.deviceno;
                config.Ip = rgv.ipaddress;
                config.Protocol = rgv.protocol;
                config.CpuType = rgv.model;
                config.Port = int.Parse(rgv.port);
                config.Rack = int.Parse(rgv.rack);
                config.Slot = int.Parse(rgv.slot);
                config.Timeout = rgv.timeoutms;
                config.Rgv = new RgvProtocolConfig();
                config.Rgv.StatusDbNumber = rgv.statusdb;
                config.Rgv.CommandDbNumber = rgv.commanddb;
                config.Rgv.FeedbackDbNumber = rgv.feedbackdb;
                config.Rgv.WriteEnabled = rgv.writeenabled;
                configs.Add(config);
            }

            return configs;
        }
    }
}
