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

        /// <summary>漏扫补录：按托盘补一条实际监管码记录，走 WMS 先行流程。</summary>
        Task<ScanReportResult> ReportMissingAsync(MissingScanRequest request, string sourceIp,
            CancellationToken cancellationToken = default);

        /// <summary>人工删除未成功上传的扫码记录，并回退本地已扫数量；不影响 WMS 已确认数量。</summary>
        Task<ScanReportResult> DeleteFailedAsync(long recordId, CancellationToken cancellationToken = default);

        /// <summary>扫码枪配置：返回当前活动托盘、国内/国外模式及扫码进度。</summary>
        Task<ScanGunConfigResult> GetGunConfigAsync(int stationGroup, CancellationToken cancellationToken);

        /// <summary>扫码枪补发视觉 NG 或漏扫补箱，由 WCS 判定并写入 PLC 结果。</summary>
        Task<ScanGunReportResult> GunReportAsync(ScanGunReportRequest request, string sourceIp,
            CancellationToken cancellationToken = default);

        /// <summary>WMS 有明确结论后，按扫码顺序把结果写入 PLC；前序未完成时置为暂缓。</summary>
        Task ResolvePlcAsync(long recordId, CancellationToken cancellationToken);

        /// <summary>
        /// 前托 WMS 上报完成后，补写本站在暂缓状态下积压的 PLC 扫码结果。
        /// </summary>
        Task FlushPendingPlcAsync(int stationGroup, CancellationToken cancellationToken);
    }
}
