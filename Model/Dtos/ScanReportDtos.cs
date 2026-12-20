using System.Text.Json.Serialization;

namespace Model.Dtos
{
    /// <summary>视觉扫码上报请求。PLC1 按站群关联当前唯一的拆垛任务。</summary>
    public class ScanReportRequest
    {
        // 站群编号，例如 61 表示 61xx。
        public int StationGroup { get; set; }

        /// <summary>视觉可选填当前被识别的托盘号，用于复核。字符串保留前导零。</summary>
        public string? PalletNo { get; set; }

        // 可附带当前 WCS 任务号，用于区分同一托盘的不同拆垛任务。
        public string? TaskNo { get; set; }

        // OK 为识别成功，NG 为识别失败。
        public string RecognitionStatus { get; set; } = "";

        // 生产日期；未识别时传字符串 0。
        public string? ProductionDate { get; set; }

        // 产品批号；未识别时传字符串 0。
        public string? ProductBatchNo { get; set; }

        // 有效日期；未识别时传字符串 0。
        public string? ExpiryDate { get; set; }

        // 产品追溯码；未识别时传字符串 0。
        public string? TraceCode { get; set; }

        // 内部管理码，也就是箱码；未识别时传字符串 0。
        public string? InternalCode { get; set; }

        // 仅服务内部使用：标记本次为漏扫补录，不参与外部报文反序列化。
        [JsonIgnore]
        public bool MissingScan { get; set; }
    }

    /// <summary>漏扫补录请求：托盘号必填，其余扫码信息按实际箱子填写。</summary>
    public sealed class MissingScanRequest : ScanReportRequest
    {
        /// <summary>补录原因，写入处理说明便于追溯。</summary>
        public string? Reason { get; set; }
    }

    /// <summary>人工补发可指定 WMS 出库任务及原请求流水，直接按监管码回传实绩。</summary>
    public sealed class ScanResendRequest : ScanReportRequest
    {
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? WmsTaskId { get; set; }

        public string? RequestId { get; set; }

        public string? Workstation { get; set; }
    }

    /// <summary>
    /// 扫码上报处理结果：服务层返回，Controller 再转成对端看到的响应体。
    /// </summary>
    public class ScanReportResult
    {
        // 是否成功
        public bool Success { get; set; }

        // 业务码：200 成功、400 参数错误、500 系统异常（与 HTTP 状态码一致）
        public int Code { get; set; }

        // 处理说明。WMS 未对接时说明记录已保存并等待转发。
        public string Message { get; set; } = "";

        // 本次接收的条数：新增入库为 1，重复上报为 0
        public int Count { get; set; }

        // 记录接收时间（新增为本次时间，重复为原记录时间）
        public DateTime ReceivedAt { get; set; }

        // 是否重复上报，保留旧响应字段以兼容既有调用方。
        public bool Duplicate { get; set; }

        // 本次处理涉及的扫码记录主键，供前端刷新或人工补发。
        public long RecordId { get; set; }

    }

    /// <summary>
    /// 扫码上报响应体（返回给对端的 JSON 结构）：{ code, success, message, data }。
    /// </summary>
    public class ScanReportResponse
    {
        // 业务码：200 成功、400 参数错误、500 系统异常
        public int Code { get; set; }

        // 是否成功
        public bool Success { get; set; }

        // 提示信息，成功为 ok，失败为具体原因
        public string Message { get; set; } = "";

        // 数据部分。已保存后即使等待WMS，也会返回记录主键。
        public ScanReportData? Data { get; set; }
    }

    /// <summary>
    /// 扫码上报成功后返回的数据部分。
    /// </summary>
    public class ScanReportData
    {
        // 已保存的扫码记录主键，失败时可用来追踪并从前端人工补发。
        public long RecordId { get; set; }

        // 本次接收条数：新增入库为 1，重复上报为 0
        public int Count { get; set; }

        // 接收时间，格式 yyyy-MM-dd HH:mm:ss（含时分秒）
        public string Date { get; set; } = "";

        // 是否重复上报
        public bool Duplicate { get; set; }
    }

    /// <summary>扫码枪配置查询结果：当前站群模式、活动托盘和扫码进度。</summary>
    public sealed class ScanGunConfigResult
    {
        public bool Success { get; set; }

        public int Code { get; set; }

        public string Message { get; set; } = "";

        public int StationGroup { get; set; }

        /// <summary>本站群当前是否有可补扫的活动托盘。</summary>
        public bool HasActivePallet { get; set; }

        public string? PalletNo { get; set; }

        public long TaskId { get; set; }

        public long WmsTaskId { get; set; }

        /// <summary>true=国内（扫追溯码），false=国外（扫箱码）。</summary>
        public bool Domestic { get; set; }

        /// <summary>模式名称：国内 / 国外。</summary>
        public string Mode { get; set; } = "";

        /// <summary>应扫的码类型：追溯码 / 箱码。</summary>
        public string CodeType { get; set; } = "";

        public int PlanQuantity { get; set; }

        public int ScannedQuantity { get; set; }

        /// <summary>当前托盘待补发的 NG 记录数量。</summary>
        public int PendingNgCount { get; set; }
    }

    /// <summary>扫码枪补发/补箱请求：只上送站群和扫到的码。</summary>
    public sealed class ScanGunReportRequest
    {
        public int StationGroup { get; set; }

        public string Code { get; set; } = "";

        /// <summary>可选托盘号，用于现场核对；不填时按站群活动托盘处理。</summary>
        public string? PalletNo { get; set; }
    }

    /// <summary>扫码枪补发/补箱处理结果。</summary>
    public sealed class ScanGunReportResult
    {
        public bool Success { get; set; }

        public int Code { get; set; }

        public string Message { get; set; } = "";

        public long RecordId { get; set; }

        /// <summary>补发（命中 NG 记录）/ 上传（漏扫新增记录）。</summary>
        public string Action { get; set; } = "";

        public string? PalletNo { get; set; }

        /// <summary>本次写入 PLC 的结果：0 未写，1 合格，2 不合格。</summary>
        public int PlcResult { get; set; }

        public string Mode { get; set; } = "";

        public int PlanQuantity { get; set; }

        public int ScannedQuantity { get; set; }
    }
}
