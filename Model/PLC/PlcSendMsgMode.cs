namespace Model.PLC
{
    /// <summary>
    /// PLC 发送缓存（plcsendmsg）的下发方式。
    /// 新版拆垛业务按点位写入，原始字节模式用于兼容历史调用。
    /// </summary>
    public static class PlcSendMsgMode
    {
        // 整块字节数组：按 dbnumber + startbyte + payload(hex) 一次写入。保留原始字节与历史记录兼容
        public const int Bytes = 0;

        // 按点位：按 stationno + signalname 在代码中定位，再按该点位的数据类型写入 signalvalue
        public const int Signal = 1;
    }
}
