namespace Model.PLC
{
    /// <summary>
    /// 运行时信号点位：由代码协议定义生成，偏移量已解析成「起始字节 + 位号」。
    /// 点位级读写只按 ByteOffset + Length 访问 DB，不整块覆盖 DB。
    /// 放在 Model 层是为了让 Interface 的 IPlcService 能直接把它作为返回类型。
    /// </summary>
    public sealed class SignalPoint
    {
        // 点位列表中的稳定显示编号
        public int Id { get; set; }

        // 所属设备编码（PLC1~PLC4）
        public string Plccode { get; set; } = "";

        // 工位号
        public int StationNo { get; set; }

        // PLC IP（来自设备连接配置）
        public string PlcIp { get; set; } = "";

        // 信号名称
        public string SignalName { get; set; } = "";

        // 数据类型：bool / int / string[N]
        public string DataType { get; set; } = "";

        // 偏移量原始字符串「字节.位」，如 64.1
        public string Offset { get; set; } = "";

        // 占用字节数：bool=1、int=2、string[N]=2+N
        public int Length { get; set; }

        // DB 块号（500 写入块 / 600 只读块）
        public int DbNumber { get; set; }

        // 起始字节
        public int ByteOffset { get; set; }

        // bool 在该字节内的位号（0~7），非 bool 恒为 0
        public int Bit { get; set; }

        /// <summary>是否字符串类型。</summary>
        public bool IsString => DataType.StartsWith("string[", StringComparison.OrdinalIgnoreCase);

        /// <summary>字符串最大字符数（S7 String 占 2+N 字节）。</summary>
        public int StringMaxLength => IsString ? Math.Max(0, Length - 2) : 0;
    }
}
