using Model.Dtos;
using Model.Tasks;
using Model.Entities;
using System.Text.Json;

namespace Interface.Scheduling
{
    /// <summary>WMS 业务调用。null 表示服务暂不可用或回执待确认，false 表示明确拒绝。</summary>
    public interface IWmsTaskClient
    {
        Task<WmsOrderResponse?> QueryOrderAsync(string orderNo, CancellationToken token);
        // 保留原业务组的调用入口，WMS 回执待确认时保留当前步骤。
        Task NotifyReturnAsync(TaskInfo task, CancellationToken token);
        Task NotifyStackInboundAsync(TaskInfo task, string[] palletNos, CancellationToken token);
        // null 表示接口待接入或结果待确认，false 表示 WMS 明确拒绝。
        // 实现应按 WCS 任务号幂等处理。
        Task<bool?> ConfirmDestackAsync(TaskInfo task, CancellationToken token)
            => Task.FromResult<bool?>(null);
        Task<bool?> RequestReturnAsync(TaskInfo task, CancellationToken token)
            => Task.FromResult<bool?>(null);
        Task<bool?> RequestStackInboundAsync(TaskInfo task, string[] palletNos, CancellationToken token)
            => Task.FromResult<bool?>(null);
        Task<WmsPalletResponse?> QueryPalletAsync(string orderNo, string palletNo, CancellationToken token);
        Task<WmsPalletResponse?> QueryPalletAsync(string orderNo, string palletNo, int station, CancellationToken token)
            => QueryPalletAsync(orderNo, palletNo, token);
        /// <summary>按 WCS 送达工位查询数据库中的 WMS 入库口编码。</summary>
        string? GetInboundPort(int station) => null;
        Task<JsonElement?> QueryProgressAsync(string? orderNo, CancellationToken token)
            => Task.FromResult<JsonElement?>(null);
        Task<JsonElement?> QueryOutboundPalletAsync(WmsOutboundPalletQuery request, CancellationToken token)
            => Task.FromResult<JsonElement?>(null);
        Task<WmsOperationReceipt?> ReportOutboundAsync(WmsOutboundReportRequest request, CancellationToken token)
            => Task.FromResult<WmsOperationReceipt?>(null);
        Task<WmsOperationReceipt?> RequestPickReturnAsync(WmsPickReturnRequest request, CancellationToken token)
            => Task.FromResult<WmsOperationReceipt?>(null);
        Task<WmsOperationReceipt?> RequestEmptyPalletsAsync(WmsEmptyPalletsRequest request, CancellationToken token)
            => Task.FromResult<WmsOperationReceipt?>(null);
    }
}
