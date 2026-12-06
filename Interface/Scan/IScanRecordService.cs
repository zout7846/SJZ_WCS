using Model.Dtos;

namespace Interface.Scan
{
    /// <summary>
    /// 扫码上报服务：接收上位机（扫码端）上报的产品信息，校验后落 scanrecord 表。
    /// </summary>
    public interface IScanRecordService
    {
        /// <summary>检查站群对应的 PLC 会话、心跳和 DB500 扫码标志读取。</summary>
        Task<ScanReportResult> CheckConnectionAsync(int stationGroup, CancellationToken cancellationToken);

        /// <summary>
        /// 保存视觉扫码信息，等待 WMS 返回后再决定是否写入 PLC。
        /// </summary>
        /// <param name="request">站群、识别结果和扫码信息</param>
        /// <param name="sourceIp">上报方 IP（Controller 从请求连接取值，可为空）</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <returns>处理结果，含扫码记录主键</returns>
        Task<ScanReportResult> ReportAsync(ScanReportRequest request, string sourceIp,
            CancellationToken cancellationToken = default);

        /// <summary>根据扫码记录补录数据，或使用独立的 WMS 参数回传实绩。</summary>
        Task<ScanReportResult> ResendAsync(long recordId, ScanReportRequest request,
            CancellationToken cancellationToken = default);
    }
}
