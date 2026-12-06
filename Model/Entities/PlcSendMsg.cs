using Model.PLC;
using SqlSugar;

namespace Model.Entities
{
    /// <summary>
    /// PLC 发送缓存表：WCS 要下发给 PLC 的命令先落库，再由后台服务按顺序发送。
    /// 网络抖动或 PLC 掉线时不丢命令，支持重试、查询、手动补发。
    /// <para>
    /// 下发方式由 <see cref="sendmode"/> 决定：
    /// 按点位（PlcSendMsgMode.Signal）= 用 stationno + signalname 在代码中查找点位后按位写，是业务下发的默认方式；
    /// 整块字节数组（PlcSendMsgMode.Bytes）= 按 dbnumber + startbyte + payload(hex) 一次写入，
    /// 保留原始字节发送和历史调用兼容；新版拆垛业务按点位下发。
    /// </para>
    /// </summary>
    public class PlcSendMsg
    {
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
        public long id { get; set; }

        public string plccode { get; set; } = "";       // 目标设备编号，如 PLC1

        // 下发方式：0=整块字节数组（原始字节/历史记录），1=按点位。见 PlcSendMsgMode
        public int sendmode { get; set; } = PlcSendMsgMode.Bytes;

        // 按点位下发：工位号（如 6105）；字节数组模式下为 0
        public int stationno { get; set; }

        // 按点位下发：信号名称（与代码点位名称一致）
        public string signalname { get; set; } = "";

        // 按点位下发：写入值。bool 用 true/false 或 1/0，int 用十进制，string 直接传文本
        public string signalvalue { get; set; } = "";

        public int dbnumber { get; set; }               // 字节数组模式的目标 DB 号（如 500）
        public int startbyte { get; set; }              // 字节数组模式的起始字节
        public string payload { get; set; } = "";       // 字节数组模式的报文（hex 字符串）

        public string businesstype { get; set; } = "";  // 业务类型，如"拆垛任务下发"（可空）
        public string businessid { get; set; } = "";    // 关联业务号/任务号（可空）
        public int status { get; set; }                 // 发送状态：0待发送 1已发送 2发送失败待重试 3已放弃
        public int retrycount { get; set; }             // 已重试次数
        public int maxretry { get; set; } = 3;          // 最大重试次数
        public string lasterror { get; set; } = "";     // 最近一次失败原因
        public DateTime createtime { get; set; }        // 创建时间

        // SqlSugar 建表时默认所有列 NOT NULL；要允许为空必须显式 IsNullable = true
        [SugarColumn(IsNullable = true)]
        public DateTime? sendtime { get; set; }         // 发送成功时间（未发送为空）

        public DateTime updatetime { get; set; }        // 最后更新时间
    }
}
