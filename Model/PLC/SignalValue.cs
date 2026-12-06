namespace Model.PLC
{
    /// <summary>按点位读取一个信号的结果（点位元信息 + 解码后的值）。</summary>
    public class SignalValue
    {
        // 点位主键
        public int Id { get; set; }

        // 设备编码
        public string Plccode { get; set; } = "";

        // 工位号
        public int StationNo { get; set; }

        // 信号名称
        public string SignalName { get; set; } = "";

        // 数据类型
        public string DataType { get; set; } = "";

        // DB 块号
        public int DbNumber { get; set; }

        // 偏移量（起始位）
        public string Offset { get; set; } = "";

        // 长度（字节）
        public int Length { get; set; }

        // 解码后的值：bool → true/false，int → 十进制，string[N] → 文本
        public string Value { get; set; } = "";

        // 是否成功
        public bool Success { get; set; }

        // 失败原因
        public string ErrorMessage { get; set; } = "";
    }
}
