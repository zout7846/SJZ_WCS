using SqlSugar;

namespace Model.Entities
{
    /// <summary>
    /// 扫码上报记录表：上位机（扫码端）上报的产品信息落这张表，字段与上报报文一一对应。
    /// 保存识别数据、托盘归属、处理状态和接收信息。
    /// </summary>
    /// 索引：按追溯码、内部管理码查记录最常用，建索引避免全表扫。
    [SugarIndex("idx_scanrecord_tracecode", nameof(tracecode), OrderByType.Asc)]
    [SugarIndex("idx_scanrecord_internalcode", nameof(internalcode), OrderByType.Asc)]
    public class ScanRecord
    {
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
        public long id { get; set; }

        [SugarColumn(IsNullable = true)]
        public int? stationgroup { get; set; }

        /// <summary>已关联任务的托盘号，或待关联时视觉原报的托盘号。</summary>
        [SugarColumn(Length = 10, IsNullable = true)]
        public string? palletno { get; set; }

        /// <summary>本站群当前拆垛任务的主键。待关联时为空。</summary>
        [SugarColumn(IsNullable = true)]
        public long? taskid { get; set; }

        [SugarColumn(Length = 2, IsNullable = true)]
        public string? recognitionstatus { get; set; }

        // 生产日期（统一存 YYYY-MM-DD）
        [SugarColumn(Length = 10)]
        public string productiondate { get; set; } = "";

        // 产品批号
        [SugarColumn(Length = 32)]
        public string productbatchno { get; set; } = "";

        // 有效日期（统一存 YYYY-MM-DD）
        [SugarColumn(Length = 10)]
        public string expirydate { get; set; } = "";

        // 产品追溯码
        [SugarColumn(Length = 64)]
        public string tracecode { get; set; } = "";

        // 内部管理码
        [SugarColumn(Length = 64)]
        public string internalcode { get; set; } = "";

        // 上报方 IP（服务器从请求连接里取）
        [SugarColumn(Length = 64)]
        public string sourceip { get; set; } = "";

        // 扫码来源：视觉 / 扫码枪补发 / 扫码枪上传。历史记录默认视觉。
        [SugarColumn(Length = 16, IsNullable = false, DefaultValue = "视觉")]
        public string scansource { get; set; } = "视觉";

        // 服务器接收时间
        public DateTime receivedat { get; set; } = DateTime.Now;

        // WMS未对接时为“待转发”，成功或失败由完整流程更新。
        [SugarColumn(Length = 32, IsNullable = false, DefaultValue = "待转发")]
        public string processstatus { get; set; } = "待转发";

        // 当前处理结果说明，便于操作员判断是否需要人工补发。
        [SugarColumn(Length = 255, IsNullable = true)]
        public string? processmessage { get; set; }

        // 视觉超时重试的累计次数。重复上报只在原记录上累加，不再新增扫码记录。
        public int retrycount { get; set; }

        // WMS 最近一次监管码上报返回的累计确认数量，用于零拆回库发车前校验。
        [SugarColumn(IsNullable = true)]
        public int? wmsconfirmedquantity { get; set; }

        // WMS 最近一次监管码上报返回的剩余数量。
        [SugarColumn(IsNullable = true)]
        public int? wmsremainingquantity { get; set; }

        // 1 表示本站群前一托盘上报未完成，PLC 结果暂缓下发，待前托完成后补写。
        public int plcpending { get; set; }

        // 本次应写入 PLC 的结果：0 未决定，1 合格，2 不合格。
        // WMS 有明确结论后先记录，PLC 写失败或前序未完成时由后台按该值补写。
        public int plcresult { get; set; }
    }
}
