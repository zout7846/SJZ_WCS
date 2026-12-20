using Model.RGV;

namespace Interface.PLC;

/// <summary>RGV 协议业务入口，底层仍复用 IPlcService 的 S7 连接和读写锁。</summary>
public interface IRgvService
{
    /// <summary>获取全部 RGV 的内存快照，不访问设备。</summary>
    IReadOnlyList<RgvSnapshot> GetSnapshots();
    /// <summary>按车号获取快照；不存在或非 RGV 时返回 null。</summary>
    RgvSnapshot? GetSnapshot(string name);
    /// <summary>只读刷新单车；采集失败返回明确错误并作废旧状态。</summary>
    Task<RgvSnapshot> RefreshAsync(string name, CancellationToken cancellationToken = default);
    /// <summary>后台逐车采集；单车通讯失败不影响其他车。</summary>
    Task PollOnceAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// 实时核对车载任务及送货申请后读取DB22托盘条码，不用下发数据代替识别结果。
    /// 车辆回显任务号异常时，可用本任务托盘号按 DB22 托盘码兜底认定同一任务。
    /// </summary>
    Task<string> ReadPalletNoAsync(string name, int expectedTaskNo, CancellationToken cancellationToken = default,
        string? expectedPalletNo = null);
    /// <summary>返回同次接货的 RGV PLC（S7 DB22）托盘号和车载 TCP 相机的扫码结果。相机回包按 ASCII 解码。</summary>
    Task<RgvPickupCodes> ReadPickupCodesAsync(string name, int expectedTaskNo,
        CancellationToken cancellationToken = default, string? expectedPalletNo = null)
        => throw new NotSupportedException("当前RGV服务没有实现TCP扫码");
    /// <summary>在现有接货任务上发送 DB21.0 复位，保留任务号和路由。</summary>
    Task RequestPickupResetAsync(string name, int expectedTaskNo, CancellationToken token)
        => throw new NotSupportedException("当前 RGV 服务没有实现接货复位");
    /// <summary>先发送安全位置，再发布接货异常标志。</summary>
    Task ReportPickupFaultAsync(string name, int expectedTaskNo, CancellationToken token)
        => throw new NotSupportedException("当前 RGV 服务没有实现接货异常下发");
    /// <summary>异常点人工核验：车辆停稳载货时直接触发相机，不参考接货/送货申请。</summary>
    Task<string> ScanPalletAtFaultAsync(string name, int expectedTaskNo, CancellationToken token)
        => throw new NotSupportedException("当前 RGV 服务没有实现异常点扫码");
    /// <summary>实时检查后写任务号和当前阶段目标，再置下发完成；目的地等本阶段完成后再清理。</summary>
    /// <param name="name">数据库中的 RGV 编码，例如 RGV01。</param>
    /// <param name="request">整数任务号、两个目的地及下发阶段。</param>
    /// <param name="cancellationToken">取消本次操作。</param>
    Task<RgvDispatchResult> DispatchAsync(string name, RgvDispatchRequest request, CancellationToken cancellationToken = default);
    /// <summary>本阶段任务完成后清理 DB21：接货完成清接货目的地，送货完成清任务号和两个目的地。</summary>
    Task ClearCompletedStageAsync(string name, int taskNo, bool delivery, CancellationToken token = default)
        => throw new NotSupportedException("当前RGV服务没有实现任务完成清理");
}
